import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend, connectionListeners, remoteManagerIds } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: { status: string; reconnected: boolean }) => void>(),
  remoteManagerIds: new Set<string>()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((handler: (change: { status: string; reconnected: boolean }) => void) => {
    connectionListeners.add(handler);
    return () => { connectionListeners.delete(handler); };
  })
}));

// isRemoteSessionManager is pulled in by process.svelte to filter out remote managers
// (only local sessions are reconciled through the local bridge). Drive it via a set.
vi.mock('$lib/utils/source', () => ({
  isRemoteSessionManager: (smId?: string) => !!smId && remoteManagerIds.has(smId)
}));

function emitConnectionChange(change: { status: string; reconnected: boolean }) {
  connectionListeners.forEach((h) => h(change));
}

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
}

/** Encode a plain ASCII string to base64 (matches what the session server sends). */
function b64(text: string): string {
  return btoa(text);
}

/** Decode a Uint8Array back to a string for test assertions. */
function fromBytes(data: Uint8Array): string {
  return new TextDecoder().decode(data);
}

import {
  processStore, bytesToBase64,
  PENDING_SPAWN_SILENCE_MS, MAX_PENDING_SPAWNS, MAX_RETAINED_EXITED_PROCESSES, WHEN_RENDERED_BOUND_MS
} from './process.svelte';
import { interruptions } from './interruptions.svelte';
import { noteCellSize, resetCellSizeForTests } from '$lib/terminal/cell-pixels';
import { autoContinueSetting } from './auto-continue.svelte';

describe('processStore', () => {
  beforeEach(() => {
    handlers.clear();
    remoteManagerIds.clear();
    mockSend.mockClear();
    processStore.cleanup();
    processStore.initialize();
  });

  describe('spawnProcess', () => {
    it('sends process:spawn with sessionManagerId, command, cols, rows', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);

      expect(mockSend).toHaveBeenCalledOnce();
      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('process:spawn');
      expect(payload.sessionManagerId).toBe('sm-1');
      expect(payload.command).toBe('bash');
      expect(payload.cols).toBe(80);
      expect(payload.rows).toBe(24);
      expect(payload.correlationId).toEqual(expect.any(String));
    });

    it('sends process:spawn with optional args', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24, ['-l', '--norc']);

      const [, payload] = mockSend.mock.calls[0];
      expect(payload.args).toEqual(['-l', '--norc']);
    });

    it("a restart of what an upgrade cut off carries the user's auto-continue setting, only when it is off", () => {
      processStore.spawnProcess('sm-1', 'claude', 80, 24, [], false, undefined, undefined, undefined, 'old-proc');
      expect(mockSend.mock.calls[0][1]).toMatchObject({ continueOf: 'old-proc' });
      expect(mockSend.mock.calls[0][1]).not.toHaveProperty('autoContinue');

      autoContinueSetting.apply(false);
      try {
        processStore.spawnProcess('sm-1', 'claude', 80, 24, [], false, undefined, undefined, undefined, 'old-proc');
        expect(mockSend.mock.calls[1][1]).toMatchObject({ continueOf: 'old-proc', autoContinue: false });
        // Not a restart: nothing to continue, nothing to say.
        processStore.spawnProcess('sm-1', 'bash', 80, 24);
        expect(mockSend.mock.calls[2][1]).not.toHaveProperty('autoContinue');
      } finally {
        autoContinueSetting.apply(true);
      }
    });

    it('returns the correlationId for matching spawned responses', () => {
      const cid = processStore.spawnProcess('sm-1', 'bash', 80, 24);

      expect(typeof cid).toBe('string');
      expect(cid.length).toBeGreaterThan(0);
      const [, payload] = mockSend.mock.calls[0];
      expect(payload.correlationId).toBe(cid);
    });
  });

  describe('adoptProcess', () => {
    it('rebinds a known process to the manager that just proved it alive, so its next attach reaches that host', () => {
      processStore.adoptProcess('proc-r', 'sm-old', 'claude');
      // The link to the backend came back: restore re-verified the process under a NEW manager id.
      processStore.adoptProcess('proc-r', 'sm-new', 'claude');
      expect(processStore.getProcess('proc-r')?.sessionManagerId).toBe('sm-new');

      mockSend.mockClear();
      processStore.attachProcess('proc-r');
      expect(mockSend).toHaveBeenCalledWith('process:attach', expect.objectContaining({
        processId: 'proc-r', sessionManagerId: 'sm-new'
      }));
    });

    it('keeps everything else about a known process', () => {
      processStore.adoptProcess('proc-k', 'sm-1', 'htop', 120, 40);
      processStore.adoptProcess('proc-k', 'sm-1', 'other', 80, 24);
      const p = processStore.getProcess('proc-k');
      expect(p?.command).toBe('htop');
      expect(p?.cols).toBe(120);
    });
  });

  describe('process:spawned message', () => {
    it('updates store with new process entry', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('process:spawned', {
        correlationId,
        processId: 'proc-1',
        pid: 1234,
        sessionManagerId: 'sm-1'
      });

      const proc = processStore.getProcess('proc-1');
      expect(proc).toBeDefined();
      expect(proc!.id).toBe('proc-1');
      expect(proc!.pid).toBe(1234);
      expect(proc!.sessionManagerId).toBe('sm-1');
      expect(proc!.command).toBe('bash');
      expect(proc!.state).toBe('running');
      expect(proc!.kind).toBe('pty');
      expect(proc!.exitCode).toBeNull();
      expect(proc!.cols).toBe(80);
      expect(proc!.rows).toBe(24);
    });

    // A program that quits at once can have its exit forwarded before the reply naming it.
    it('keeps an exit that arrived BEFORE process:spawned, for the block to claim once', () => {
      processStore.spawnProcess('sm-1', 'nope', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('process:exited', { processId: 'proc-early', exitCode: 127 });
      emit('process:spawned', { correlationId, processId: 'proc-early', pid: 1, sessionManagerId: 'sm-1' });

      expect(processStore.getProcess('proc-early')!.state).toBe('exited');
      expect(processStore.getProcess('proc-early')!.exitCode).toBe(127);
      expect(processStore.takeEarlyExit('proc-early')).toEqual({ exitCode: 127 });
      expect(processStore.takeEarlyExit('proc-early')).toBeNull();
    });

    it('ignores process:spawned without matching correlationId', () => {
      emit('process:spawned', {
        correlationId: 'unknown',
        processId: 'proc-x',
        pid: 999,
        sessionManagerId: 'sm-1'
      });

      expect(processStore.getProcess('proc-x')).toBeUndefined();
    });
  });

  describe('process:output message', () => {
    it('routes base64-decoded bytes to correct process via output callback', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('process:spawned', {
        correlationId,
        processId: 'proc-1',
        pid: 1234,
        sessionManagerId: 'sm-1'
      });

      const outputData: string[] = [];
      processStore.onOutput('proc-1', (data) => outputData.push(fromBytes(data)));

      emit('process:output', { processId: 'proc-1', data: b64('hello world') });

      expect(outputData).toEqual(['hello world']);
    });

    // Output can arrive before process:spawned itself has been handled — the daemon starts
    // notifying the moment the process writes, while the reply is still travelling back over a
    // bridge. This used to be dropped by a `processes.get(id)` guard sitting in front of the
    // buffer, which cost an interactive shell its prompt: bash prints it exactly once, so the
    // terminal rendered nothing but whitespace for the rest of its life. Only remote sessions
    // showed it, because locally the round trip is too short for the race to land.
    it('replays output that arrived BEFORE process:spawned was handled', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      // The prompt beats the spawn reply.
      emit('process:output', { processId: 'proc-early', data: b64('user@host:~$ ') });
      emit('process:spawned', {
        correlationId,
        processId: 'proc-early',
        pid: 7,
        sessionManagerId: 'sm-1'
      });

      const seen: string[] = [];
      processStore.onOutput('proc-early', (data) => seen.push(fromBytes(data)));

      expect(seen).toEqual(['user@host:~$ ']);
    });

    // The buffer must not become a leak now that it accepts ids the store has never seen.
    it('bounds how many unknown processes can hold a buffer', () => {
      for (let i = 0; i < 40; i++) {
        emit('process:output', { processId: `ghost-${i}`, data: b64('x') });
      }

      // The oldest are evicted; the most recent are still replayable.
      const recent: string[] = [];
      processStore.onOutput('ghost-39', (d) => recent.push(fromBytes(d)));
      expect(recent).toEqual(['x']);

      const evicted: string[] = [];
      processStore.onOutput('ghost-0', (d) => evicted.push(fromBytes(d)));
      expect(evicted).toEqual([]);
    });

    // A consumer cannot subscribe until process:spawned tells it the processId, so anything
    // the process writes before that round trip completes arrives with no listener attached.
    // Dropping it cost Claude its stream-json `system/init` line and hung the chat on
    // "Starting..." forever.
    it('replays output that arrived before the consumer subscribed', () => {
      processStore.spawnProcess('sm-1', 'claude', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      // Process greets immediately — before anyone calls onOutput.
      emit('process:output', { processId: 'proc-1', data: b64('{"type":"system"}\n') });

      const outputData: string[] = [];
      processStore.onOutput('proc-1', (data) => outputData.push(fromBytes(data)));

      expect(outputData).toEqual(['{"type":"system"}\n']);
    });

    it('replays buffered chunks in arrival order, then streams live output', () => {
      processStore.spawnProcess('sm-1', 'claude', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      emit('process:output', { processId: 'proc-1', data: b64('first ') });
      emit('process:output', { processId: 'proc-1', data: b64('second ') });

      const outputData: string[] = [];
      processStore.onOutput('proc-1', (data) => outputData.push(fromBytes(data)));

      emit('process:output', { processId: 'proc-1', data: b64('third') });

      expect(outputData.join('')).toBe('first second third');
    });

    it('does not replay buffered output to a second, later subscriber', () => {
      processStore.spawnProcess('sm-1', 'claude', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      emit('process:output', { processId: 'proc-1', data: b64('greeting') });

      const first: string[] = [];
      processStore.onOutput('proc-1', (data) => first.push(fromBytes(data)));

      const second: string[] = [];
      processStore.onOutput('proc-1', (data) => second.push(fromBytes(data)));

      expect(first).toEqual(['greeting']);
      expect(second).toEqual([]);
    });

    // (Removed: 'does not buffer output for unknown processes'. It asserted that output for an
    // id the store has not registered is discarded — which is exactly how a remote PTY lost its
    // prompt, since 'unknown' includes 'not known YET' while process:spawned is still in
    // flight. Its real concern was unbounded growth, and that is now asserted directly by
    // 'bounds how many unknown processes can hold a buffer'; the replay it forbade is asserted
    // by 'replays output that arrived BEFORE process:spawned was handled'.)

    it('caps the pre-subscription buffer, dropping oldest chunks first', () => {
      processStore.spawnProcess('sm-1', 'claude', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      // 256KB cap; emit ~384KB in 64KB chunks so the earliest are evicted.
      const chunk = 'x'.repeat(64 * 1024);
      for (let i = 0; i < 6; i++) {
        emit('process:output', { processId: 'proc-1', data: b64(chunk) });
      }

      let replayed = 0;
      processStore.onOutput('proc-1', (data) => { replayed += data.length; });

      expect(replayed).toBeLessThanOrEqual(256 * 1024);
      expect(replayed).toBeGreaterThan(0);
    });

    // This asserted that output for a process the store has not registered is DISCARDED, even
    // when a consumer had explicitly subscribed to that id. That is the defect, not a
    // safeguard: 'unknown' includes 'not known YET', which is the normal case for a remote PTY
    // whose first bytes beat process:spawned home. Honouring it cost an interactive shell its
    // prompt permanently. What actually matters is that output is never delivered to the WRONG
    // process, which is what this now checks.
    it('never routes output to a different processes listener', () => {
      const mine: string[] = [];
      const theirs: string[] = [];
      processStore.onOutput('proc-mine', (d) => mine.push(fromBytes(d)));
      processStore.onOutput('proc-theirs', (d) => theirs.push(fromBytes(d)));

      emit('process:output', { processId: 'proc-mine', data: b64('for me') });

      expect(mine).toEqual(['for me']);
      expect(theirs).toEqual([]);
    });

    it('supports multiple output listeners per process', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      const out1: string[] = [];
      const out2: string[] = [];
      processStore.onOutput('proc-1', (d) => out1.push(fromBytes(d)));
      processStore.onOutput('proc-1', (d) => out2.push(fromBytes(d)));

      emit('process:output', { processId: 'proc-1', data: b64('data') });

      expect(out1).toEqual(['data']);
      expect(out2).toEqual(['data']);
    });

    it('unsubscribe stops delivery', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      const out: string[] = [];
      const unsub = processStore.onOutput('proc-1', (d) => out.push(fromBytes(d)));

      emit('process:output', { processId: 'proc-1', data: b64('first') });
      unsub();
      emit('process:output', { processId: 'proc-1', data: b64('second') });

      expect(out).toEqual(['first']);
    });
  });

  /**
   * B11: a pipes frame carries the ring seq of its newest chunk. Listeners get it, buffered early
   * output keeps it, and whenRendered waits until a frame at or past a completion's outputSeq has
   * been consumed (and laid out).
   */
  describe('output seq and whenRendered', () => {
    it('passes each frame\'s seq to the listeners, buffered frames included', () => {
      emit('process:output', { processId: 'p-seq', data: b64('a'), seq: 3 });
      const seen: Array<[string, number | undefined]> = [];
      processStore.onOutput('p-seq', (d, seq) => seen.push([fromBytes(d), seq]));
      emit('process:output', { processId: 'p-seq', data: b64('b'), seq: 5 });
      emit('process:output', { processId: 'p-seq', data: b64('c') }); // a PTY-shaped frame
      expect(seen).toEqual([['a', 3], ['b', 5], ['c', undefined]]);
    });

    // whenRendered gives up after WHEN_RENDERED_BOUND_MS on the real clock, so a stall that long
    // on a loaded runner resolved it false and failed these. Its timer runs on a fake clock here:
    // the verdict is the seq logic, and the bound passes only when the test advances it.
    it('resolves once a frame at or past the seq is consumed', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
      try {
        processStore.onOutput('p-r', () => {});
        emit('process:output', { processId: 'p-r', data: b64('x'), seq: 1 });
        let rendered: boolean | undefined;
        void processStore.whenRendered('p-r', 4).then((r) => { rendered = r; });
        emit('process:output', { processId: 'p-r', data: b64('y'), seq: 3 });
        await vi.advanceTimersByTimeAsync(30);
        expect(rendered).toBeUndefined();
        emit('process:output', { processId: 'p-r', data: b64('z'), seq: 6 });
        await vi.waitFor(() => expect(rendered).toBe(true));
      } finally {
        vi.useRealTimers();
      }
    });

    it('resolves at once when the seq was already consumed', async () => {
      processStore.onOutput('p-done', () => {});
      emit('process:output', { processId: 'p-done', data: b64('x'), seq: 9 });
      await expect(processStore.whenRendered('p-done', 9)).resolves.toBe(true);
    });

    it('a replay from the top makes a completion wait for the replay to reach it', async () => {
      processStore.onOutput('p-rep', () => {});
      emit('process:output', { processId: 'p-rep', data: b64('live'), seq: 10 });
      // Reattach: the ring replays from its first chunk with its own numbers.
      emit('process:output', { processId: 'p-rep', data: b64('old'), seq: 2 });
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] }); // the bound, as above
      try {
        let rendered: boolean | undefined;
        void processStore.whenRendered('p-rep', 8).then((r) => { rendered = r; });
        await vi.advanceTimersByTimeAsync(30);
        expect(rendered).toBeUndefined();
        emit('process:output', { processId: 'p-rep', data: b64('more'), seq: 8 });
        await vi.waitFor(() => expect(rendered).toBe(true));
      } finally {
        vi.useRealTimers();
      }
    });

    it('is not watched when nothing is subscribed, or when the subscriber goes', async () => {
      await expect(processStore.whenRendered('p-none', 1)).resolves.toBe(false);
      const unsub = processStore.onOutput('p-gone', () => {});
      const pending = processStore.whenRendered('p-gone', 5);
      unsub();
      await expect(pending).resolves.toBe(false);
      expect(processStore.retainedCounts()).toMatchObject({ consumedSeqs: 0, seqWaiters: 0 });
    });

    it('is not watched when the document is hidden', async () => {
      processStore.onOutput('p-hidden', () => {});
      vi.stubGlobal('document', { hidden: true });
      try {
        await expect(processStore.whenRendered('p-hidden', 1)).resolves.toBe(false);
      } finally {
        vi.unstubAllGlobals();
      }
    });

    it('gives up at its bound', async () => {
      vi.useFakeTimers();
      try {
        processStore.onOutput('p-slow', () => {});
        const pending = processStore.whenRendered('p-slow', 100);
        vi.advanceTimersByTime(WHEN_RENDERED_BOUND_MS);
        await expect(pending).resolves.toBe(false);
        expect(processStore.retainedCounts().seqWaiters).toBe(0);
      } finally {
        vi.useRealTimers();
      }
    });
  });

  describe('process:exited message', () => {
    it('updates process state to exited with exit code', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      emit('process:exited', { processId: 'proc-1', exitCode: 0 });

      const proc = processStore.getProcess('proc-1');
      expect(proc!.state).toBe('exited');
      expect(proc!.exitCode).toBe(0);
      expect(proc!.exitedAt).toEqual(expect.any(String));
    });

    it('records non-zero exit codes', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      emit('process:exited', { processId: 'proc-1', exitCode: 137 });

      expect(processStore.getProcess('proc-1')!.exitCode).toBe(137);
    });
  });

  describe('backgroundProcess', () => {
    it('sends process:background and updates local state', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();

      processStore.backgroundProcess('proc-1');

      expect(mockSend).toHaveBeenCalledWith('process:background', { processId: 'proc-1', sessionManagerId: 'sm-1' });
      expect(processStore.getProcess('proc-1')!.state).toBe('backgrounded');
    });

    it('ignores background for unknown processes', () => {
      processStore.backgroundProcess('unknown');
      expect(mockSend).not.toHaveBeenCalled();
    });

    it('ignores background for exited processes', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      emit('process:exited', { processId: 'proc-1', exitCode: 0 });
      mockSend.mockClear();

      processStore.backgroundProcess('proc-1');

      expect(mockSend).not.toHaveBeenCalled();
    });
  });

  describe('foregroundProcess', () => {
    it('sends process:foreground and backgrounds current foreground', () => {
      // Create two processes
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId: cid1, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      processStore.spawnProcess('sm-1', 'vim', 80, 24);
      const cid2 = mockSend.mock.calls[1][1].correlationId;
      emit('process:spawned', { correlationId: cid2, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1' });

      // foreground proc-1 to make it the current fg
      processStore.foregroundProcess('proc-1');
      mockSend.mockClear();

      // Now foreground proc-2 should background proc-1
      processStore.foregroundProcess('proc-2');

      expect(mockSend).toHaveBeenCalledWith('process:foreground', { processId: 'proc-2', sessionManagerId: 'sm-1' });
      expect(processStore.getProcess('proc-1')!.state).toBe('backgrounded');
      expect(processStore.foregroundProcessId).toBe('proc-2');
    });

    it('ignores foreground for unknown processes', () => {
      processStore.foregroundProcess('unknown');
      expect(mockSend).not.toHaveBeenCalled();
    });

    it('ignores foreground for exited processes', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      emit('process:exited', { processId: 'proc-1', exitCode: 0 });
      mockSend.mockClear();

      processStore.foregroundProcess('proc-1');

      expect(mockSend).not.toHaveBeenCalled();
    });
  });

  describe('foreground fallback', () => {
    it('selects next eligible process when backgrounding foreground process', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId: cid1, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      processStore.spawnProcess('sm-1', 'vim', 80, 24);
      const cid2 = mockSend.mock.calls[1][1].correlationId;
      emit('process:spawned', { correlationId: cid2, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1' });

      // Make proc-2 foreground
      processStore.foregroundProcess('proc-2');

      // Background proc-2 should fall back to proc-1
      processStore.backgroundProcess('proc-2');

      expect(processStore.foregroundProcessId).toBe('proc-1');
    });

    it('sets foreground to null when no eligible processes remain', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId: cid1, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      processStore.foregroundProcess('proc-1');
      processStore.backgroundProcess('proc-1');

      expect(processStore.foregroundProcessId).toBeNull();
    });
  });

  describe('killProcess', () => {
    it('sends process:kill', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();

      void processStore.killProcess('proc-1');

      expect(mockSend).toHaveBeenCalledWith('process:kill', expect.objectContaining({
        processId: 'proc-1', sessionManagerId: 'sm-1', correlationId: expect.any(String)
      }));
    });

    // A kill used to be a void fire-and-forget that silently did nothing for an id this store did
    // not know. A caller deciding whether to forget a chat's record could not tell "killed" from
    // "never sent" from "refused" — every route below must end in a definite outcome.

    function spawned(processId = 'proc-1') {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls.at(-1)![1].correlationId;
      emit('process:spawned', { correlationId, processId, pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();
    }

    function killRequest() {
      const call = mockSend.mock.calls.find(([type]) => type === 'process:kill');
      return call?.[1] as { processId: string; correlationId: string; sessionManagerId: string };
    }

    it('refuses an unknown process it has no manager for, without sending, and says why', async () => {
      const outcome = await processStore.killProcess('unknown');
      expect(outcome).toMatchObject({ ok: false, reason: 'unknown-process' });
      expect(mockSend).not.toHaveBeenCalled();
    });

    it('kills an unknown process when the caller names its manager', async () => {
      const pending = processStore.killProcess('not-yet-registered', { sessionManagerId: 'sm-9' });
      expect(killRequest()).toMatchObject({ processId: 'not-yet-registered', sessionManagerId: 'sm-9' });
      emit('process:killed', { processId: 'not-yet-registered' });
      expect(await pending).toEqual({ ok: true });
    });

    it('resolves ok on process:killed for that process, and on its exit', async () => {
      spawned('proc-1');
      const killed = processStore.killProcess('proc-1');
      emit('process:killed', { processId: 'someone-else' });
      emit('process:killed', { processId: 'proc-1' });
      expect(await killed).toEqual({ ok: true });

      spawned('proc-2');
      const exited = processStore.killProcess('proc-2');
      emit('process:exited', { processId: 'proc-2', exitCode: 137 });
      expect(await exited).toEqual({ ok: true });
    });

    it('is already done for a process it saw exit', async () => {
      spawned('proc-1');
      emit('process:exited', { processId: 'proc-1', exitCode: 0 });
      mockSend.mockClear();
      expect(await processStore.killProcess('proc-1')).toEqual({ ok: true });
      expect(mockSend).not.toHaveBeenCalled();
    });

    it('reports a refusal matched on its own correlation id only', async () => {
      spawned('proc-1');
      const pending = processStore.killProcess('proc-1');
      emit('process:error', { error: 'not mine', correlationId: 'other-request' });
      emit('process:error', { error: 'denied', correlationId: killRequest().correlationId });
      expect(await pending).toEqual({ ok: false, reason: 'backend', message: 'denied' });
    });

    it('treats the owning host reporting the process gone as stopped', async () => {
      spawned('proc-1');
      const pending = processStore.killProcess('proc-1');
      emit('process:error', {
        error: "Process 'proc-1' not found", processId: 'proc-1', code: 'not-found',
        correlationId: killRequest().correlationId
      });
      expect(await pending).toEqual({ ok: true });
    });

    it('settles on silence and on the link dropping', async () => {
      vi.useFakeTimers();
      try {
        spawned('proc-1');
        const silent = processStore.killProcess('proc-1', { timeoutMs: 500 });
        vi.advanceTimersByTime(501);
        expect(await silent).toMatchObject({ ok: false, reason: 'timeout' });
      } finally {
        vi.useRealTimers();
      }

      const dropped = processStore.killProcess('proc-1');
      emitConnectionChange({ status: 'disconnected', reconnected: false });
      expect(await dropped).toMatchObject({ ok: false, reason: 'disconnected' });
    });
  });

  describe('AI process spawn', () => {
    it('treats claude command as a regular pty process with no special handling', () => {
      processStore.spawnProcess('sm-1', 'claude', 120, 40);

      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('process:spawn');
      expect(payload.command).toBe('claude');
      expect(payload.cols).toBe(120);
      expect(payload.rows).toBe(40);
    });

    it('claude process appears as regular pty in store', () => {
      processStore.spawnProcess('sm-1', 'claude', 120, 40);
      const correlationId = mockSend.mock.calls[0][1].correlationId;

      emit('process:spawned', {
        correlationId,
        processId: 'proc-claude',
        pid: 5678,
        sessionManagerId: 'sm-1'
      });

      const proc = processStore.getProcess('proc-claude');
      expect(proc!.kind).toBe('pty');
      expect(proc!.command).toBe('claude');
      expect(proc!.state).toBe('running');
    });
  });

  describe('processes getter', () => {
    it('exposes all tracked processes', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      expect(processStore.processes.size).toBe(1);
      expect(processStore.processes.has('proc-1')).toBe(true);
    });
  });

  describe('getProcessesForSessionManager', () => {
    it('returns only processes belonging to the given session manager', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const cid1 = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId: cid1, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      processStore.spawnProcess('sm-2', 'zsh', 80, 24);
      const cid2 = mockSend.mock.calls[1][1].correlationId;
      emit('process:spawned', { correlationId: cid2, processId: 'proc-2', pid: 2, sessionManagerId: 'sm-2' });

      const sm1Procs = processStore.getProcessesForSessionManager('sm-1');
      expect(sm1Procs).toHaveLength(1);
      expect(sm1Procs[0].id).toBe('proc-1');
    });
  });

  describe('interruptProcesses (a daemon restarted or was replaced under them)', () => {
    it('stops routing to them without inventing an exit code, and leaves other managers alone', () => {
      processStore.adoptProcess('p-dead', 'sm-retired', 'claude');
      processStore.adoptProcess('p-live', 'sm-new', 'bash');

      processStore.interruptProcesses(['p-dead', 'ghost']);

      const dead = processStore.getProcess('p-dead');
      // Either retired from the map or marked exited — never running, never with an exit code.
      expect(dead?.state ?? 'exited').toBe('exited');
      expect(dead?.exitCode ?? null).toBeNull();
      expect(processStore.getProcess('p-live')?.state).toBe('running');
    });

    it('is what process:interrupted does', () => {
      processStore.adoptProcess('p-1', 'sm-1', 'htop');
      emit('process:interrupted', { processIds: ['p-1'], reason: 'daemon-restarted' });
      expect(processStore.getProcess('p-1')?.state ?? 'exited').toBe('exited');
    });
  });

  describe('takeUnread', () => {
    it('asks the process\'s own session manager and answers with what that question got', async () => {
      processStore.adoptProcess('proc-1', 'sm-1', 'sleep 2');
      mockSend.mockClear();

      const answer = processStore.takeUnread('proc-1', 'block-1');
      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('process:take-unread');
      expect(payload).toMatchObject({ processId: 'proc-1', typist: 'block-1', sessionManagerId: 'sm-1', correlationId: expect.any(String) });

      emit('process:take-unread:result', { correlationId: payload.correlationId, processId: 'proc-1', text: 'ls\n', withheld: false });
      expect(await answer).toMatchObject({ ok: true, value: { text: 'ls\n', withheld: false } });
    });
  });

  describe('sendInput', () => {
    it('sends process:input with processId, base64 data and the process\'s own session manager', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();

      processStore.sendInput('proc-1', 'ls -la\n');

      // Inferred from the process record: omitting it routes to the DEFAULT session manager.
      expect(mockSend).toHaveBeenCalledWith('process:input', {
        processId: 'proc-1',
        data: b64('ls -la\n'),
        sessionManagerId: 'sm-1',
        correlationId: expect.any(String)
      });
    });

    it('lets an explicit session manager id override the recorded one', () => {
      processStore.adoptProcess('proc-9', 'sm-recorded', 'claude');
      mockSend.mockClear();

      processStore.sendInput('proc-9', 'x', 'sm-explicit');

      expect(mockSend.mock.calls[0][1].sessionManagerId).toBe('sm-explicit');
    });

    it('omits the id only for a process it has never heard of and was not told about', () => {
      processStore.sendInput('ghost', 'x');
      expect(mockSend.mock.calls[0][1]).toEqual({ processId: 'ghost', data: b64('x'), correlationId: expect.any(String) });
    });

    /**
     * B11: a refusal of this write is told from anyone else's by the id it was sent with, so the
     * store mints one per write and hands it back.
     */
    it('mints a fresh correlation id per write and returns the one it sent', () => {
      const a = processStore.sendInput('proc-1', 'x', 'sm-1');
      const b = processStore.sendInput('proc-1', 'y', 'sm-1');
      expect(a).not.toBe(b);
      expect(mockSend.mock.calls[0][1].correlationId).toBe(a);
      expect(mockSend.mock.calls[1][1].correlationId).toBe(b);
    });

    it('marks a turn-starting write, and only that one', () => {
      processStore.sendInput('proc-1', 'prompt', 'sm-1', { turnStart: true });
      processStore.sendInput('proc-1', 'answer', 'sm-1');
      processStore.sendInput('proc-1', 'answer', 'sm-1', { turnStart: false });
      expect(mockSend.mock.calls[0][1].turnStart).toBe(true);
      expect('turnStart' in mockSend.mock.calls[1][1]).toBe(false);
      expect('turnStart' in mockSend.mock.calls[2][1]).toBe(false);
    });

    it('names the block that typed the keys, and only when one is given', () => {
      processStore.sendInput('proc-1', 'ls', 'sm-1', { typist: 'block-1' });
      processStore.sendInput('proc-1', 'ls', 'sm-1');
      expect(mockSend.mock.calls[0][1].typist).toBe('block-1');
      expect('typist' in mockSend.mock.calls[1][1]).toBe(false);
    });

    /**
     * `String.fromCharCode(...bytes)` passes every byte as an argument, and a large paste blew the
     * engine's argument limit with a RangeError — the input went nowhere. Encoding is chunked.
     */
    it('encodes a paste far larger than the argument limit', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();

      const big = 'é'.repeat(600_000); // 1.2 MB of UTF-8, well past any spread limit
      expect(() => processStore.sendInput('proc-1', big)).not.toThrow();

      const data = mockSend.mock.calls[0][1].data as string;
      const decoded = new TextDecoder().decode(Uint8Array.from(atob(data), (c) => c.charCodeAt(0)));
      expect(decoded).toBe(big);
    });

    it('chunks on byte boundaries without corrupting multi-byte characters', () => {
      const text = 'ab' + '日本語'.repeat(20_000) + 'yz';
      const encoded = bytesToBase64(new TextEncoder().encode(text));
      const decoded = new TextDecoder().decode(Uint8Array.from(atob(encoded), (c) => c.charCodeAt(0)));
      expect(decoded).toBe(text);
    });
  });

  describe('resizeProcess', () => {
    it('sends process:resize with processId, cols, rows', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
      mockSend.mockClear();

      processStore.resizeProcess('proc-1', 120, 40);

      expect(mockSend).toHaveBeenCalledWith('process:resize', { processId: 'proc-1', cols: 120, rows: 40, sessionManagerId: 'sm-1' });
    });

    it('carries the measured cell size on resize, attach and spawn once one is known', () => {
      noteCellSize(8.5, 17);
      try {
        processStore.spawnProcess('sm-1', 'bash', 80, 24);
        expect(mockSend.mock.calls[0][1]).toMatchObject({ cellWidth: 8.5, cellHeight: 17 });
        const correlationId = mockSend.mock.calls[0][1].correlationId;
        emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });
        mockSend.mockClear();

        processStore.resizeProcess('proc-1', 120, 40);
        expect(mockSend).toHaveBeenCalledWith('process:resize',
          { processId: 'proc-1', cols: 120, rows: 40, sessionManagerId: 'sm-1', cellWidth: 8.5, cellHeight: 17 });

        mockSend.mockClear();
        processStore.resyncProcess('proc-1', 120, 40);
        expect(mockSend.mock.calls[0][1]).toMatchObject({ cellWidth: 8.5, cellHeight: 17 });
      } finally {
        resetCellSizeForTests();
      }
    });
  });

  describe('PTY session lifecycle via process protocol', () => {
    function spawnAndCreate(smId: string, cmd: string) {
      processStore.spawnProcess(smId, cmd, 80, 24);
      const correlationId = mockSend.mock.calls[mockSend.mock.calls.length - 1][1].correlationId;
      emit('process:spawned', { correlationId, processId: `proc-${cmd}`, pid: 100, sessionManagerId: smId });
      return `proc-${cmd}`;
    }

    it('spawns a PTY process and receives base64-decoded output via onOutput', () => {
      const procId = spawnAndCreate('sm-1', 'bash');
      const received: string[] = [];
      processStore.onOutput(procId, (data) => received.push(fromBytes(data)));

      emit('process:output', { processId: procId, data: b64('hello world\r\n') });

      expect(received).toEqual(['hello world\r\n']);
    });

    it('sends base64-encoded input via sendInput after spawn', () => {
      const procId = spawnAndCreate('sm-1', 'bash');
      mockSend.mockClear();

      processStore.sendInput(procId, 'ls\r');

      expect(mockSend).toHaveBeenCalledWith('process:input', {
        processId: procId,
        data: b64('ls\r'),
        sessionManagerId: 'sm-1',
        correlationId: expect.any(String)
      });
    });

    it('sends resize via resizeProcess after spawn', () => {
      const procId = spawnAndCreate('sm-1', 'bash');
      mockSend.mockClear();

      processStore.resizeProcess(procId, 120, 40);

      expect(mockSend).toHaveBeenCalledWith('process:resize', { processId: procId, cols: 120, rows: 40, sessionManagerId: 'sm-1' });
    });

    it('kills process via killProcess after spawn', () => {
      const procId = spawnAndCreate('sm-1', 'bash');
      mockSend.mockClear();

      void processStore.killProcess(procId);

      expect(mockSend).toHaveBeenCalledWith('process:kill', expect.objectContaining({ processId: procId, sessionManagerId: 'sm-1' }));
    });

    it('transitions to exited state on process:exited', () => {
      const procId = spawnAndCreate('sm-1', 'bash');

      emit('process:exited', { processId: procId, exitCode: 0 });

      const proc = processStore.getProcess(procId);
      expect(proc!.state).toBe('exited');
      expect(proc!.exitCode).toBe(0);
    });

    it('unsubscribes output listener via returned cleanup function', () => {
      const procId = spawnAndCreate('sm-1', 'bash');
      const received: string[] = [];
      const unsub = processStore.onOutput(procId, (data) => received.push(fromBytes(data)));

      emit('process:output', { processId: procId, data: b64('before') });
      unsub();
      emit('process:output', { processId: procId, data: b64('after') });

      expect(received).toEqual(['before']);
    });
  });

  describe('reconcile on bridge reconnect', () => {
    function spawnLive(smId: string, procId: string) {
      processStore.spawnProcess(smId, 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[mockSend.mock.calls.length - 1][1].correlationId;
      emit('process:spawned', { correlationId, processId: procId, pid: 1, sessionManagerId: smId });
    }

    it('sends session:reconcile grouped by session manager on reconnect', () => {
      spawnLive('sm-1', 'proc-a');
      spawnLive('sm-1', 'proc-b');
      spawnLive('sm-2', 'proc-c');
      mockSend.mockClear();

      emitConnectionChange({ status: 'connected', reconnected: true });

      expect(mockSend).toHaveBeenCalledOnce();
      const [type, payload] = mockSend.mock.calls[0];
      expect(type).toBe('session:reconcile');
      const sessions = payload.sessions as { sessionManagerId: string; processIds: string[] }[];
      const sm1 = sessions.find((s) => s.sessionManagerId === 'sm-1');
      const sm2 = sessions.find((s) => s.sessionManagerId === 'sm-2');
      expect(sm1!.processIds.sort()).toEqual(['proc-a', 'proc-b']);
      expect(sm2!.processIds).toEqual(['proc-c']);
    });

    it.each(['connection:daemonRestarted', 'connection:daemonUpgraded'])(
      'asks on %s for this computer too: the page\'s own link never dropped', (event) => {
        spawnLive('sm-1', 'chat-1');
        mockSend.mockClear();

        emit(event, { connectionKey: 'me@host:22', previousDaemonInstanceId: 'd-x' });
        expect(mockSend).not.toHaveBeenCalled();

        emit(event, { connectionKey: 'local', daemonInstanceId: 'd-2', previousDaemonInstanceId: 'd-1' });
        expect(mockSend).toHaveBeenCalledWith('session:reconcile', {
          sessions: [{ sessionManagerId: 'sm-1', processIds: ['chat-1'], daemonInstanceId: 'd-1' }]
        });
      });

    it('excludes remote session managers (reconciled via the workspace path)', () => {
      remoteManagerIds.add('sm-remote');
      spawnLive('sm-1', 'proc-local');
      spawnLive('sm-remote', 'proc-remote');
      mockSend.mockClear();

      emitConnectionChange({ status: 'connected', reconnected: true });

      const [, payload] = mockSend.mock.calls[0];
      const sessions = payload.sessions as { sessionManagerId: string }[];
      expect(sessions.map((s) => s.sessionManagerId)).toEqual(['sm-1']);
    });

    it('excludes exited processes', () => {
      spawnLive('sm-1', 'proc-a');
      spawnLive('sm-1', 'proc-b');
      emit('process:exited', { processId: 'proc-b', exitCode: 0 });
      mockSend.mockClear();

      emitConnectionChange({ status: 'connected', reconnected: true });

      const [, payload] = mockSend.mock.calls[0];
      const sessions = payload.sessions as { sessionManagerId: string; processIds: string[] }[];
      expect(sessions[0].processIds).toEqual(['proc-a']);
    });

    it('does not send when there are no live local processes', () => {
      remoteManagerIds.add('sm-remote');
      spawnLive('sm-remote', 'proc-remote');
      mockSend.mockClear();

      emitConnectionChange({ status: 'connected', reconnected: true });

      expect(mockSend).not.toHaveBeenCalled();
    });

    it('does not reconcile on the first connect (reconnected=false)', () => {
      spawnLive('sm-1', 'proc-a');
      mockSend.mockClear();

      emitConnectionChange({ status: 'connected', reconnected: false });

      expect(mockSend).not.toHaveBeenCalled();
    });

    it('does not reconcile on disconnect', () => {
      spawnLive('sm-1', 'proc-a');
      mockSend.mockClear();

      emitConnectionChange({ status: 'disconnected', reconnected: false });

      expect(mockSend).not.toHaveBeenCalled();
    });
  });

  /**
   * The daemon refuses an unnamed takeover — which is what stops two windows stealing each
   * other's PTYs on every reload — so a deliberate takeover has to name the holder the refusal
   * reported. An ordinary attach must keep sending none.
   */
  // A replay with a hole in it is worse than none: for a full-screen program the bytes that went
  // are usually the ones that drew the screen. The subscriber is told, and repaints from the
  // daemon's screen instead (InlinePtyTerminal's resyncFromScreen).
  describe('a gap in the pre-subscription buffer', () => {
    it('says nothing when the buffer held everything', () => {
      emit('process:output', { processId: 'proc-whole', data: b64('menu') });
      const onGap = vi.fn();
      processStore.onOutput('proc-whole', () => {}, onGap);
      expect(onGap).not.toHaveBeenCalled();
    });

    it('reports bytes dropped for the byte cap, after replaying what is left', () => {
      const big = 'x'.repeat(96 * 1024);
      for (let i = 0; i < 4; i++) emit('process:output', { processId: 'proc-full', data: b64(big) });
      const order: string[] = [];
      processStore.onOutput('proc-full', () => order.push('chunk'), () => order.push('gap'));
      expect(order.at(-1)).toBe('gap');
      expect(order.filter((o) => o === 'chunk').length).toBeGreaterThan(0);
    });

    it('reports a buffer evicted for the process cap, even with nothing left to replay', () => {
      emit('process:output', { processId: 'proc-evicted', data: b64('menu') });
      for (let i = 0; i < 40; i++) emit('process:output', { processId: `other-${i}`, data: b64('x') });
      const seen: string[] = [];
      const onGap = vi.fn();
      processStore.onOutput('proc-evicted', (d) => seen.push(fromBytes(d)), onGap);
      expect(seen).toEqual([]);
      expect(onGap).toHaveBeenCalledTimes(1);
    });

    it('reports a gap once, to the first subscriber', () => {
      emit('process:output', { processId: 'proc-once', data: b64('menu') });
      for (let i = 0; i < 40; i++) emit('process:output', { processId: `filler-${i}`, data: b64('x') });
      const first = vi.fn();
      const second = vi.fn();
      processStore.onOutput('proc-once', () => {}, first)();
      processStore.onOutput('proc-once', () => {}, second);
      expect(first).toHaveBeenCalledTimes(1);
      expect(second).not.toHaveBeenCalled();
    });
  });

  describe('resyncProcess', () => {
    it('attaches with geometry and a correlation id, and leaves the foreground alone', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-fg', pid: 1, sessionManagerId: 'sm-1' });
      processStore.foregroundProcess('proc-fg');
      const fgBefore = processStore.foregroundProcessId;
      mockSend.mockClear();

      const id = processStore.resyncProcess('proc-other', 100, 30);

      const [, payload] = mockSend.mock.calls.find((c) => c[0] === 'process:attach')!;
      expect(payload).toMatchObject({ processId: 'proc-other', cols: 100, rows: 30, correlationId: id });
      expect(payload).not.toHaveProperty('takeover');
      expect(processStore.foregroundProcessId).toBe(fgBefore);
    });
  });

  describe('attach and takeover', () => {
    it('sends no takeover for an ordinary attach', () => {
      processStore.attachProcess('proc-1', 'sm-1');
      const [, payload] = mockSend.mock.calls.find((c) => c[0] === 'process:attach')!;
      expect(payload).not.toHaveProperty('takeover');
    });

    it('names the holder when the user takes a process over', () => {
      processStore.attachProcess('proc-1', 'sm-1', 80, 24, 'client-other');
      const [, payload] = mockSend.mock.calls.find((c) => c[0] === 'process:attach')!;
      expect(payload).toMatchObject({ processId: 'proc-1', takeover: 'client-other' });
    });

    it('carries the holder into the interruption a refused attach raises', () => {
      emit('process:error', {
        processId: 'proc-held', code: 'held-elsewhere', error: 'held', holderClientId: 'client-2'
      });
      expect(interruptions.entryFor('proc-held')?.holderClientId).toBe('client-2');
    });
  });

  describe('cleanup', () => {
    it('clears state and unsubscribes from messages', () => {
      processStore.spawnProcess('sm-1', 'bash', 80, 24);
      const correlationId = mockSend.mock.calls[0][1].correlationId;
      emit('process:spawned', { correlationId, processId: 'proc-1', pid: 1, sessionManagerId: 'sm-1' });

      expect(processStore.getProcess('proc-1')).toBeDefined();

      processStore.cleanup();

      expect(processStore.getProcess('proc-1')).toBeUndefined();
      expect(processStore.processes.size).toBe(0);
      expect(processStore.foregroundProcessId).toBeNull();

      // Subsequent messages are ignored
      emit('process:spawned', { correlationId: 'x', processId: 'proc-2', pid: 2, sessionManagerId: 'sm-1' });
      expect(processStore.getProcess('proc-2')).toBeUndefined();
    });
  });

  // A page stays open for days; none of the per-process bookkeeping may outlive what it tracks.
  describe('retention', () => {
    function spawned(processId: string): void {
      const cid = processStore.spawnProcess('sm-1', 'bash', 80, 24);
      emit('process:spawned', { correlationId: cid, processId, pid: 1, sessionManagerId: 'sm-1' });
    }

    it('drops a process id from the output listeners when its last subscriber leaves', () => {
      const a = processStore.onOutput('proc-1', () => {});
      const b = processStore.onOutput('proc-1', () => {});
      expect(processStore.retainedCounts().outputListeners).toBe(1);
      a();
      expect(processStore.retainedCounts().outputListeners).toBe(1);
      b();
      expect(processStore.retainedCounts().outputListeners).toBe(0);
      b(); // idempotent
      expect(processStore.retainedCounts().outputListeners).toBe(0);
    });

    it('forgets a spawn whose reply never comes, on silence', () => {
      vi.useFakeTimers();
      try {
        processStore.spawnProcess('sm-1', 'bash', 80, 24);
        expect(processStore.retainedCounts().pendingSpawns).toBe(1);
        vi.advanceTimersByTime(PENDING_SPAWN_SILENCE_MS + 1);
        expect(processStore.retainedCounts()).toMatchObject({ pendingSpawns: 0, pendingSpawnDeadlines: 0 });
      } finally {
        vi.useRealTimers();
      }
    });

    it('forgets a spawn the backend refused', () => {
      const cid = processStore.spawnProcess('sm-1', 'nope', 80, 24);
      emit('process:error', { correlationId: cid, error: 'not found' });
      expect(processStore.retainedCounts()).toMatchObject({ pendingSpawns: 0, pendingSpawnDeadlines: 0 });
    });

    it('forgets the deadline of an answered spawn', () => {
      spawned('proc-1');
      expect(processStore.retainedCounts()).toMatchObject({ pendingSpawns: 0, pendingSpawnDeadlines: 0 });
    });

    it('caps spawns in flight, evicting the oldest', () => {
      for (let i = 0; i < MAX_PENDING_SPAWNS + 10; i++) processStore.spawnProcess('sm-1', 'bash', 80, 24);
      expect(processStore.retainedCounts().pendingSpawns).toBe(MAX_PENDING_SPAWNS);
      expect(processStore.retainedCounts().pendingSpawnDeadlines).toBe(MAX_PENDING_SPAWNS);
    });

    it('keeps only the most recent exited processes, and never a running one', () => {
      spawned('alive');
      const total = MAX_RETAINED_EXITED_PROCESSES + 20;
      for (let i = 0; i < total; i++) {
        spawned(`p-${i}`);
        emit('process:exited', { processId: `p-${i}`, exitCode: 0 });
      }
      expect(processStore.retainedCounts().processes).toBe(MAX_RETAINED_EXITED_PROCESSES + 1);
      expect(processStore.getProcess('alive')?.state).toBe('running');
      expect(processStore.getProcess('p-0')).toBeUndefined();
      expect(processStore.getProcess(`p-${total - 1}`)?.state).toBe('exited');
    });

    it('treats a confirmed kill as the end of the process', () => {
      spawned('proc-k');
      emit('process:killed', { processId: 'proc-k' });
      expect(processStore.getProcess('proc-k')?.state).toBe('exited');
    });
  });
});

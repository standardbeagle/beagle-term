import { describe, it, expect } from 'vitest';
import type { Execution, TerminalOutput } from '$lib/types/terminal';
import {
  cleanLine, executionShelfLine, executionShelfState, followsAfterResize, formatElapsed, isLiveExecution,
  isQueuedExecution, lastLineOf, lastOutputLine, liveChatsForPane, liveExecutionsOutOfView, neighbourIndex,
  orderShelfItems, sessionManagerOf, splitOverflow,
  SHELF_VISIBLE_MAX, type PaneExecution
} from './live-shelf';

const T0 = Date.parse('2026-11-16T10:00:00Z');

function exec(id: string, over: Partial<Execution> = {}): Execution {
  return { id, command: `cmd ${id}`, sessionId: 's', startTime: new Date(T0), outputs: [], ...over };
}

function text(content: string, at = T0): TerminalOutput {
  return { type: 'text', block: { content, stream: 'stdout', timestamp: new Date(at).toISOString() } } as TerminalOutput;
}

const PTY: TerminalOutput = { type: 'pty', args: [] };

describe('isLiveExecution', () => {
  it('is live while running, and not once ended, dismissed or backgrounded', () => {
    expect(isLiveExecution(exec('a'))).toBe(true);
    expect(isLiveExecution(exec('a', { endTime: new Date() }))).toBe(false);
    expect(isLiveExecution(exec('a', { dismissed: 'user' }))).toBe(false);
    // A backgrounded block is the dock's background list's now, not the pane's.
    expect(isLiveExecution(exec('a', { backgrounded: true }))).toBe(false);
  });

  it('leaves out a queued block: it is not running, and its clock is its time in the queue', () => {
    const queued = exec('pending-0b1c');
    expect(isQueuedExecution(queued)).toBe(true);
    expect(isLiveExecution(queued)).toBe(false);
    // Started: renamed to the daemon's id, and live like any other.
    expect(isLiveExecution(exec('exec-0b1c'))).toBe(true);
  });
});

describe('liveExecutionsOutOfView', () => {
  const rendered: PaneExecution[] = [
    { execution: exec('m1'), parked: false, pane: 'main' },
    { execution: exec('m2', { endTime: new Date() }), parked: false, pane: 'main' },
    { execution: exec('m3'), parked: false, pane: 'main' },
    { execution: exec('s1'), parked: false, pane: 'split' },
    // Another process's live terminal, mounted out of sight: it belongs to no pane on screen.
    { execution: exec('p1', { outputs: [PTY] }), parked: true, pane: 'parked' }
  ];
  const hidden = new Set(['m1', 'm2', 's1', 'p1']);

  it('lists only this pane\'s live blocks that the observer reported out of view', () => {
    const out = liveExecutionsOutOfView(rendered, 'main', (id) => hidden.has(id));
    expect(out.map((e) => e.id)).toEqual(['m1']);
  });

  it('never shows another pane\'s or a parked process\'s blocks', () => {
    expect(liveExecutionsOutOfView(rendered, 'split', (id) => hidden.has(id)).map((e) => e.id)).toEqual(['s1']);
    expect(liveExecutionsOutOfView(rendered, 'main', () => true).map((e) => e.id)).toEqual(['m1', 'm3']);
  });

  it('treats a block the observer has not reported on as visible', () => {
    expect(liveExecutionsOutOfView(rendered, 'main', () => false)).toEqual([]);
  });
});

describe('liveChatsForPane', () => {
  const chats = [
    { id: 'a', ownerProcessId: 'p1', state: 'working' as const, shown: false },
    { id: 'b', ownerProcessId: 'p2', state: 'needs-input' as const, shown: false },
    { id: 'c', ownerProcessId: null, state: 'stalled' as const, shown: false },
    { id: 'd', ownerProcessId: 'p1', state: 'ready' as const, shown: false },
    { id: 'e', ownerProcessId: 'p1', state: 'disconnected' as const, shown: false },
    { id: 'f', ownerProcessId: 'p1', state: 'working' as const, shown: true }
  ];

  it('keeps the pane process\'s busy or waiting chats that are not on screen', () => {
    expect(liveChatsForPane(chats, 'p1', 'p2').map((c) => c.id)).toEqual(['a']);
    expect(liveChatsForPane(chats, 'p2', 'p2').map((c) => c.id)).toEqual(['b', 'c']);
  });

  it('attributes an ownerless chat to the foreground process only', () => {
    expect(liveChatsForPane(chats, 'p1', 'p1').map((c) => c.id)).toEqual(['a', 'c']);
  });

  it('lists nothing for a pane with no known process', () => {
    expect(liveChatsForPane(chats, null, 'p1')).toEqual([]);
  });
});

describe('orderShelfItems', () => {
  it('puts what waits on the user first, then the newest', () => {
    const items = [
      { key: 'old', state: 'working' as const, at: 1 },
      { key: 'new', state: 'working' as const, at: 3 },
      { key: 'ask', state: 'needs-input' as const, at: 0 },
      { key: 'mid', state: 'stalled' as const, at: 2 }
    ];
    expect(orderShelfItems(items).map((i) => i.key)).toEqual(['ask', 'new', 'mid', 'old']);
  });

  it('is stable for equal keys', () => {
    const items = [
      { key: 'x', state: 'working' as const, at: 5 },
      { key: 'y', state: 'working' as const, at: 5 }
    ];
    expect(orderShelfItems(items).map((i) => i.key)).toEqual(['x', 'y']);
  });
});

describe('splitOverflow', () => {
  it('shows everything up to the cap', () => {
    expect(splitOverflow([1, 2, 3], 3)).toEqual({ shown: [1, 2, 3], overflow: 0 });
  });

  it('collapses the rest into +N, never +1', () => {
    expect(splitOverflow([1, 2, 3, 4], 3)).toEqual({ shown: [1, 2], overflow: 2 });
    expect(splitOverflow([1, 2, 3, 4, 5, 6], 3)).toEqual({ shown: [1, 2], overflow: 4 });
  });

  it('shows everything when expanded', () => {
    expect(splitOverflow([1, 2, 3, 4, 5], 3, true)).toEqual({ shown: [1, 2, 3, 4, 5], overflow: 0 });
  });

  it('defaults to the shelf cap', () => {
    const many = Array.from({ length: SHELF_VISIBLE_MAX + 2 }, (_, i) => i);
    expect(splitOverflow(many).shown.length + splitOverflow(many).overflow).toBe(many.length);
  });
});

describe('cleanLine / lastLineOf', () => {
  it('strips control sequences and collapses whitespace', () => {
    expect(cleanLine('\u001b[32mok\u001b[0m   done\t!')).toBe('ok done !');
    expect(cleanLine('\u001b]0;title\u0007prompt')).toBe('prompt');
  });

  it('keeps what a carriage-return redraw leaves on screen', () => {
    expect(cleanLine('10%\r50%\r90%')).toBe('90%');
    expect(cleanLine('line\r')).toBe('line');
  });

  it('truncates with an ellipsis', () => {
    expect(cleanLine('abcdefghij', 5)).toBe('abcd…');
  });

  it('takes the last non-blank line', () => {
    expect(lastLineOf('first\nsecond\n\n  \n')).toBe('second');
    expect(lastLineOf(undefined)).toBe('');
  });
});

describe('lastOutputLine', () => {
  it('reads the newest text, error, info, object or agent output', () => {
    expect(lastOutputLine([text('a\nb\n')])).toBe('b');
    expect(lastOutputLine([text('a'), { type: 'error', message: 'boom' }])).toBe('boom');
    expect(lastOutputLine([text('a'), { type: 'info', message: '' }])).toBe('a');
    expect(lastOutputLine([{ type: 'object', data: { displayName: '42' } } as TerminalOutput])).toBe('42');
    expect(lastOutputLine([{ type: 'ai-response', content: 'x\ny', done: false }])).toBe('y');
  });

  it('says nothing for a terminal, whose output is a screen the transcript does not hold', () => {
    expect(lastOutputLine([text('before'), PTY])).toBe('');
  });
});

describe('executionShelfState', () => {
  const block = exec('a', { outputs: [text('x', T0 + 1_000)] });

  it('is working however long a command is silent: silence alone is never a stall', () => {
    expect(executionShelfState(block, undefined, undefined, T0 + 5_000)).toBe('working');
    expect(executionShelfState(block, undefined, undefined, T0 + 60 * 60_000)).toBe('working');
    expect(executionShelfState(block, { state: 'working', lastOutputAt: new Date(T0).toISOString() }, undefined, T0 + 60 * 60_000)).toBe('working');
  });

  it('follows the daemon: waiting on the user, or idle at a prompt', () => {
    expect(executionShelfState(block, { state: 'needs-input' }, undefined, T0)).toBe('needs-input');
    expect(executionShelfState(block, { state: 'idle' }, undefined, T0)).toBe('ready');
  });

  it('is stalled when, and only when, the daemon says its working terminal has gone quiet', () => {
    expect(executionShelfState(block, { state: 'working', quiet: { since: T0 } }, undefined, T0 + 30_000)).toBe('stalled');
    // A quiet the daemon decided a moment ago is still a stall: the daemon checked; the page does not re-time it.
    expect(executionShelfState(block, { state: 'working', quiet: { since: T0 + 29_000 } }, undefined, T0 + 30_000)).toBe('stalled');
    // Quiet rides only a working state.
    expect(executionShelfState(block, { state: 'needs-input', quiet: { since: T0 } }, undefined, T0 + 30_000)).toBe('needs-input');
  });
});

describe('executionShelfLine', () => {
  it('reads a plain block from its transcript', () => {
    expect(executionShelfLine([text('hello')], { state: 'working', status: 'ignored' }, ['no'])).toBe('hello');
  });

  it('reads a terminal from the daemon: the question, then the status, then the preview', () => {
    expect(executionShelfLine([PTY], { state: 'needs-input', evidence: 'Continue? [y/N]' }, ['tail'])).toBe('Continue? [y/N]');
    expect(executionShelfLine([PTY], { state: 'working', status: 'Building 3/7' }, ['tail'])).toBe('Building 3/7');
    expect(executionShelfLine([PTY], undefined, ['one', '\u001b[1mtwo\u001b[0m'])).toBe('two');
    expect(executionShelfLine([PTY], undefined, undefined)).toBe('');
  });
});

describe('sessionManagerOf', () => {
  it('prefers the block\'s own, else the one on its pty output', () => {
    expect(sessionManagerOf(exec('a', { sessionManagerId: 'sm-a' }))).toBe('sm-a');
    expect(sessionManagerOf(exec('b', { outputs: [{ type: 'pty', args: [], sessionManagerId: 'sm-b' }] }))).toBe('sm-b');
    expect(sessionManagerOf(exec('c'))).toBeUndefined();
  });
});

describe('followsAfterResize', () => {
  const at = (scrollTop: number) => ({ scrollHeight: 1000, clientHeight: 400, scrollTop });

  it('keeps a follower following wherever the resize left it', () => {
    expect(followsAfterResize(at(0), true, 24)).toBe(true);
    expect(followsAfterResize(at(0), undefined, 24)).toBe(true);
  });

  it('resumes following when a shrinking shelf put a scrolled-up pane back at the bottom', () => {
    expect(followsAfterResize(at(590), false, 24)).toBe(true);
    expect(followsAfterResize(at(300), false, 24)).toBe(false);
  });
});

describe('neighbourIndex', () => {
  it('takes the stub now in the leaver\'s place, else the last, else none', () => {
    expect(neighbourIndex(1, 3)).toBe(1);
    expect(neighbourIndex(2, 2)).toBe(1);
    expect(neighbourIndex(0, 0)).toBe(-1);
  });
});

describe('formatElapsed', () => {
  it('formats seconds, minutes and hours', () => {
    expect(formatElapsed(-5)).toBe('0s');
    expect(formatElapsed(7_400)).toBe('7s');
    expect(formatElapsed(245_000)).toBe('4m 05s');
    expect(formatElapsed(7_380_000)).toBe('2h 03m');
  });
});

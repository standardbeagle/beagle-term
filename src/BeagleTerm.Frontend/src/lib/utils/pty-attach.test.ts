import { describe, it, expect } from 'vitest';
import { classifyAttachError, classifyInputError } from './pty-attach';

const attach = { processId: 'process:1', correlationId: 'c-1' };

describe('classifyAttachError', () => {
  it('not-found for the process is proof it is gone, whoever asked', () => {
    expect(classifyAttachError({ processId: 'process:1', code: 'not-found' }, attach)).toBe('gone');
    expect(classifyAttachError({ correlationId: 'c-1', code: 'not-found' }, attach)).toBe('gone');
  });

  it('any other refusal of THIS attach is a failure, not a verdict', () => {
    expect(classifyAttachError({ correlationId: 'c-1', processId: 'process:1' }, attach)).toBe('failed');
  });

  it('ignores another attach\'s refusal and another process\'s not-found', () => {
    expect(classifyAttachError({ correlationId: 'c-2', processId: 'process:1' }, attach)).toBe('ignore');
    expect(classifyAttachError({ processId: 'process:2', code: 'not-found' }, attach)).toBe('ignore');
    expect(classifyAttachError({ processId: 'process:1' }, { processId: 'process:1', correlationId: null }))
      .toBe('ignore');
  });

  it('held-elsewhere is the process store\'s to report', () => {
    expect(classifyAttachError({ correlationId: 'c-1', code: 'held-elsewhere' }, attach)).toBe('ignore');
  });
});

describe('classifyAttachError — a daemon that was replaced', () => {
  it('daemon-restarted for this attach or this process is a casualty, not an exit and not a failure', () => {
    expect(classifyAttachError({ correlationId: 'c-1', code: 'daemon-restarted' }, attach)).toBe('restarted');
    // A takeover attach carries its own correlation id; it names the process.
    expect(classifyAttachError({ correlationId: 'c-9', processId: 'process:1', code: 'daemon-restarted' }, attach))
      .toBe('restarted');
    expect(classifyAttachError({ processId: 'process:2', code: 'daemon-restarted' }, attach)).toBe('ignore');
  });
});

describe('classifyInputError', () => {
  it('reads a key refused because the page link is down as offline, not as a lost process', () => {
    expect(classifyInputError({ code: 'link-down' })).toBe('offline');
  });

  it('never leaves a refused write unanswered', () => {
    expect(classifyInputError({ code: 'unknown-session-manager' })).toBe('undelivered');
    expect(classifyInputError({ code: 'not-connected' })).toBe('undelivered');
    expect(classifyInputError({})).toBe('undelivered');
  });

  it('reads the proofs as proofs', () => {
    expect(classifyInputError({ code: 'not-found' })).toBe('gone');
    // Not "undelivered": that puts a Retry / Dismiss marker on a program that has simply ended.
    expect(classifyInputError({ code: 'process-exited' })).toBe('ended');
    expect(classifyInputError({ code: 'daemon-restarted' })).toBe('restarted');
  });

  it('held-elsewhere is the process store\'s to report, with its takeover', () => {
    expect(classifyInputError({ code: 'held-elsewhere' })).toBe('ignore');
  });
});

import { describe, it, expect, beforeEach } from 'vitest';
import { processMessages, MAX_KEPT_PER_PROCESS } from './process-messages.svelte';

const payload = (n: number, extra: Record<string, unknown> = {}) => ({
  messageId: `m${n}`,
  thread: 'm1',
  mode: 'mailbox',
  from: { address: '%1', paneId: '%1', name: 'lead' },
  to: '%2',
  toProcessId: 'p2',
  text: `hello ${n}`,
  sentAt: '2026-11-22T00:00:00Z',
  ...extra
});

describe('processMessages', () => {
  beforeEach(() => processMessages.reset());

  it('says nothing about a process that was sent nothing', () => {
    expect(processMessages.recent('p2')).toEqual([]);
    expect(processMessages.latest(undefined)).toBeUndefined();
  });

  it('records what reached a process, oldest first, with its sender', () => {
    processMessages.apply(payload(1));
    processMessages.apply(payload(2, { mode: 'typed', replyTo: 'm1' }));
    const recent = processMessages.recent('p2');
    expect(recent.map((m) => m.messageId)).toEqual(['m1', 'm2']);
    expect(processMessages.latest('p2')).toMatchObject({ mode: 'typed', replyTo: 'm1', from: { paneId: '%1' } });
  });

  it('ignores a frame that names no recipient, no id or no text', () => {
    processMessages.apply(payload(1, { toProcessId: null }));
    processMessages.apply(payload(2, { messageId: undefined }));
    processMessages.apply(payload(3, { text: undefined }));
    expect(processMessages.recent('p2')).toEqual([]);
  });

  it('keeps a bounded number per process', () => {
    for (let i = 1; i <= MAX_KEPT_PER_PROCESS + 5; i++) processMessages.apply(payload(i));
    const recent = processMessages.recent('p2');
    expect(recent).toHaveLength(MAX_KEPT_PER_PROCESS);
    expect(recent[0].messageId).toBe('m6');
  });

  it('forgets a process that exited', () => {
    processMessages.apply(payload(1));
    processMessages.exited('p2');
    expect(processMessages.recent('p2')).toEqual([]);
  });

  it('reads an unknown mode as mailbox, never as typed', () => {
    processMessages.apply(payload(1, { mode: 'carrier-pigeon' }));
    expect(processMessages.latest('p2')?.mode).toBe('mailbox');
  });
});

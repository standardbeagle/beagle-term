import { describe, it, expect, beforeEach } from 'vitest';
import { interviewChip, interviewPopup, isInterview } from './interview-popup.svelte';
import { newTiming } from '$lib/components/surfaces/interview/interview-model';
import type { InterviewSession } from '$lib/components/surfaces/interview/interview-state.svelte';

const data = (over: Record<string, unknown> = {}) => ({
  app: 'beagle-interview/1', html: '<p>page</p>', title: 'Plan', status: 'asking', round: 2,
  questions: [
    { id: 'a', title: 'Name?', kind: 'text' },
    { id: 'b', title: 'Pick', options: [{ id: 'x', label: 'X' }, { id: 'y', label: 'Y' }] },
    { id: 'c', title: 'Why?', kind: 'text' }
  ],
  ...over
});

const session = (over: Partial<InterviewSession> = {}): InterviewSession => ({
  round: 2, drafts: {}, timing: newTiming(0), sentRound: 0,
  roundIdentity: '', content: '', summary: {}, summaryNote: '', roundNote: '', ...over
});

describe('isInterview', () => {
  it('is a frame naming the interview app, whatever draws it', () => {
    expect(isInterview({ kind: 'frame', data: { app: 'beagle-interview/1' } })).toBe(true);
    expect(isInterview({ kind: 'frame', data: { app: 'other/1' } })).toBe(false);
    expect(isInterview({ kind: 'markdown', data: { app: 'beagle-interview/1' } })).toBe(false);
  });
});

describe('interviewChip', () => {
  it('waiting on the user: the round and how many are left, in the needs-you tone', () => {
    expect(interviewChip({ data: data(), state: 'fresh' }, undefined))
      .toEqual({ text: 'Questions · round 2 · 3 to answer', tone: 'needs', status: 'asking' });
  });

  it('counts what the drafts already answer', () => {
    const s = session({ drafts: { a: { text: 'Beagle' }, b: {}, c: {} } as never });
    expect(interviewChip({ data: data(), state: 'fresh' }, s).text).toBe('Questions · round 2 · 2 to answer');
  });

  it('an optional question is never one to answer', () => {
    const d = data();
    d.questions[2] = { ...d.questions[2], required: false } as never;
    expect(interviewChip({ data: d, state: 'fresh' }, undefined).text).toBe('Questions · round 2 · 2 to answer');
    const s = session({ drafts: { a: { text: 'Beagle' }, b: { text: 'X' }, c: {} } as never });
    expect(interviewChip({ data: d, state: 'fresh' }, s).text).toBe('Questions · round 2 · ready to send');
  });

  it('sent this round: waiting for the agent, not needs-you', () => {
    expect(interviewChip({ data: data(), state: 'fresh' }, session({ sentRound: 2 })))
      .toEqual({ text: 'Sent — waiting for the agent', tone: 'waiting', status: 'asking' });
  });

  it('a sent mark from an older round does not hold a new one', () => {
    const s = session({ round: 1, sentRound: 1 });
    expect(interviewChip({ data: data(), state: 'fresh' }, s).tone).toBe('needs');
  });

  it('thinking, summary, done and ended', () => {
    expect(interviewChip({ data: data({ status: 'thinking' }), state: 'fresh' }, undefined))
      .toMatchObject({ text: 'Questions · the agent is working', tone: 'waiting' });
    expect(interviewChip({ data: data({ status: 'summary', summary: { items: [] } }), state: 'fresh' }, undefined))
      .toMatchObject({ text: 'Questions · summary to confirm', tone: 'needs' });
    expect(interviewChip({ data: data({ status: 'done' }), state: 'fresh' }, undefined))
      .toMatchObject({ text: 'Questions · finished', tone: 'quiet' });
    expect(interviewChip({ data: data(), state: 'closed' }, undefined))
      .toMatchObject({ text: 'Questions · ended', tone: 'quiet' });
  });
});

describe('interviewPopup', () => {
  beforeEach(() => interviewPopup.reset());

  it('opens on one interview, hands its opener over once, and closes', () => {
    const opener = {} as HTMLElement;
    interviewPopup.open({ ownerProcessId: 'p1', id: 'iv' }, opener);
    expect(interviewPopup.target).toEqual({ ownerProcessId: 'p1', id: 'iv' });
    expect(interviewPopup.showing({ ownerProcessId: 'p1', id: 'iv' })).toBe(true);
    expect(interviewPopup.showing({ ownerProcessId: 'p2', id: 'iv' })).toBe(false);
    expect(interviewPopup.takeOpener()).toBe(opener);
    expect(interviewPopup.takeOpener()).toBeNull();
    interviewPopup.close();
    expect(interviewPopup.target).toBeNull();
  });
});

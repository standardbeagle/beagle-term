import { describe, it, expect, vi } from 'vitest';
import { answerToGive, canTakeBack, createGivenList, givenHeadline, givenWord, gotNoReply, hostDidNotAnswer, keepsAnswerTo, mintGivenId, parseGiven, withGiven, type GivenItem } from './given-list.svelte';
import { parsePost, needsUser } from './post-model';
import { RpcError, type RpcOutcome } from './rpc';

const HOST = 'me@box:22';
const post = (extra: Record<string, unknown> = {}) => parsePost({
  id: 'q', projectKey: 'folder:/w/app', projectName: 'app', kind: 'action', title: 'Which one?', state: 'open', answerable: true,
  question: { options: [{ id: 'pg', label: 'Postgres' }], recommended: [], multiple: false, freeText: true },
  createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', from: { processId: 'p' }, ...extra
}, HOST, 'sm-box')!;

const wire = (id: string, extra: Record<string, unknown> = {}) => ({
  id, kind: 'answer', to: 'q', title: 'Which one?', host: 'box', hostNames: [HOST, `workspace://${HOST}`], state: 'waiting',
  at: '2026-12-01T10:00:00Z', choices: ['pg'], label: 'Postgres', ...extra
});

const ok = (value: unknown): RpcOutcome<never> => ({ ok: true, value: value as never });
const no = (payload: Record<string, unknown>, message = 'no'): RpcOutcome<never> => ({ ok: false, error: new RpcError('backend', 'm', 'c', message, payload) });
const list = (...answers: RpcOutcome<never>[]) => {
  const request = vi.fn(async (_m: string, _p: Record<string, unknown>) => answers.shift() ?? ok({}));
  return { request, given: createGivenList(request as never) };
};

describe('what the user gave for a computer that is away', () => {
  it('is read only when it is one of the kinds and states there are', () => {
    expect(parseGiven(wire('1'))).toMatchObject({ id: '1', kind: 'answer', said: 'Postgres', state: 'waiting' });
    for (const bad of [null, {}, wire('1', { kind: 'setting.anything' }), wire('1', { state: 'lost' }), wire('1', { to: '' })]) expect(parseGiven(bad)).toBeNull();
  });

  it('is said as it stands, and a late answer says why', () => {
    const word = (extra: Record<string, unknown>) => givenWord(parseGiven(wire('1', extra))!, 'box');
    expect(word({})).toBe('Answered. Waiting for box to connect.');
    expect(word({ needsUpdate: true })).toBe('Answered. Waiting for BeagleTerm on box to be updated.');
    expect(word({ kind: 'setting.desktop-name', value: 'New', needsUpdate: true })).toBe('Saved. Waiting for BeagleTerm on box to be updated.');
    expect(word({ state: 'in-hand' })).toBe('Answered. It is being handed to box now.');
    expect(word({ state: 'delivered' })).toBe('Delivered to box.');
    expect(word({ state: 'refused', note: 'It was answered elsewhere first' })).toBe('Your answer came too late: it was answered elsewhere first.');
    expect(word({ kind: 'setting.desktop-name', value: 'New', state: 'refused', note: 'Changed there' })).toBe('Your change was not made: changed there.');
    expect(givenHeadline(parseGiven(wire('1', { kind: 'setting.desktop-name', title: 'Old', value: 'New' }))!)).toBe('Rename the desktop “Old” to “New”');
    for (const s of ['in-hand', 'maybe', 'delivered', 'refused', 'uncertain', 'expired']) expect(canTakeBack({ state: s } as GivenItem)).toBe(false);
  });

  it('takes the whole list each time, and never an older one', () => {
    const { given } = list();
    given.apply({ daemonInstanceId: 'a', rev: 5, items: [wire('1')] });
    given.apply({ daemonInstanceId: 'a', rev: 4, items: [] });
    expect(given.underway.map((i) => i.id)).toEqual(['1']);
    // A daemon that started since counts from the beginning.
    given.apply({ daemonInstanceId: 'b', rev: 1, items: [] });
    expect(given.underway).toEqual([]);
  });

  it('closes the question on every page that holds it until the answer has ended', () => {
    const { given } = list();
    given.apply({ daemonInstanceId: 'a', rev: 1, items: [wire('1')] });
    expect(withGiven(post(), given)).toMatchObject({ answerable: false, answerWaits: true });
    expect(needsUser(post())).toBe(true);
    expect(needsUser(withGiven(post(), given))).toBe(false);
    expect(withGiven(post({ id: 'other' }), given).answerable).toBe(true);
    given.apply({ daemonInstanceId: 'a', rev: 2, items: [wire('1', { state: 'refused', note: 'x' })] });
    expect(withGiven(post(), given).answerable).toBe(true);
    expect(given.find('answer', HOST, 'q')!.state).toBe('refused');
  });

  it('carries the answer as it was typed, with the version that was read', () => {
    const text = 'use  the second\none';
    expect(answerToGive(post(), { choices: ['pg'], text }, 'd-1', 'Which one?')).toEqual({
      id: 'd-1', host: HOST, kind: 'answer', to: 'q', title: 'Which one?',
      data: { seen: '2026-12-01T09:00:00Z', choices: ['pg'], text, label: 'Postgres' }
    });
    expect(mintGivenId()).toMatch(/^d-[0-9a-f]{32}$/);
  });

  it('a program’s own question and a page a program drew are never kept', () => {
    expect(keepsAnswerTo(post())).toBe(true);
    expect(keepsAnswerTo({ ...post(), round: {} as never })).toBe(false);
    expect(keepsAnswerTo({ ...post(), surface: { kind: 'frame' } as never })).toBe(false);
  });

  it('a refusal is the host’s word; silence and a lost bridge are not', () => {
    const e = (code: 'timeout' | 'backend' | 'disconnected', payload?: unknown) => hostDidNotAnswer(new RpcError(code, 'm', 'c', 'x', payload));
    expect([e('timeout'), e('backend', { code: 'unreachable' }), e('backend', { code: 'answered' }), e('backend'), e('disconnected')]).toEqual([true, true, false, false, false]);
  });

  it('a link that dropped after the request went may have carried it; one that was down before did not', () => {
    const e = (code: 'timeout' | 'backend' | 'disconnected', payload?: unknown) => gotNoReply(new RpcError(code, 'm', 'c', 'x', payload));
    expect([e('timeout'), e('backend', { code: 'unreachable' }), e('disconnected'), e('disconnected', { code: 'link-down' }), e('backend', { code: 'answered' })]).toEqual([true, true, true, false, false]);
    // Held for the link's return and dropped at the deadline: it never went, and nothing can be kept over that link either.
    const held = new RpcError('timeout', 'm', 'c', 'x', { code: 'link-down' });
    expect([gotNoReply(held), hostDidNotAnswer(held)]).toEqual([false, false]);
  });

  it('shows the answer that already waits when another window or the phone was first', async () => {
    const { given } = list(no({ code: 'already-waiting', item: wire('first') }, 'You answered this already'));
    expect(await given.give(answerToGive(post(), { choices: ['pg'] }, 'd-2', 'Which one?'))).toBe('You answered this already');
    expect(given.find('answer', HOST, 'q')!.id).toBe('first');
  });

  it('does not call a thing unsent whose keeping got no reply: it may be kept and go later', async () => {
    const failed = (payload?: unknown) => ({ ok: false as const, error: new RpcError('timeout', 'delivery:give', 'c', 'not sent', payload) });
    const { given } = list(failed(), failed({ code: 'link-down' }));
    expect(await given.give(answerToGive(post(), { choices: ['pg'] }, 'd-1', 'Which one?'))).toMatch(/has not confirmed it, so it may or may not have arrived$/);
    expect(await given.give(answerToGive(post(), { choices: ['pg'] }, 'd-2', 'Which one?'))).toBe('not sent');
  });

  it('taking back undoes what the page showed, back to before the first change', async () => {
    const setting = (id: string, value: string) => ({ id, host: HOST, kind: 'setting.desktop-name' as const, to: 'desk', data: { seen: ['A'], value } });
    const of = (id: string, value: string) => wire(id, { kind: 'setting.desktop-name', to: 'desk', value });
    const { given } = list(ok({ item: of('1', 'B') }), ok({ item: of('2', 'C') }), ok({ takenBack: true }));
    const [toA, toB] = [vi.fn(), vi.fn()];
    await given.give(setting('1', 'B'), toA);
    await given.give(setting('2', 'C'), toB);
    given.apply({ daemonInstanceId: 'a', rev: 1, items: [of('2', 'C')] });
    expect(await given.takeBack(given.underway[0])).toBeNull();
    expect([toA.mock.calls.length, toB.mock.calls.length, given.underway.length]).toEqual([1, 0, 0]);
  });

  it('one that a courier has in hand is not shown as taken back', async () => {
    const { given } = list(no({ code: 'in-hand' }, 'It is being handed over, so it may be there already'));
    given.apply({ daemonInstanceId: 'a', rev: 1, items: [wire('1')] });
    expect(await given.takeBack(given.underway[0])).toMatch(/handed over/);
    expect(given.underway).toHaveLength(1);
  });
});

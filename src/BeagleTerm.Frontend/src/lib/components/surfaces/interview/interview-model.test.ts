import { describe, it, expect } from 'vitest';
import {
  addItem, collectAnswers, IDLE_CAP_MS, isAnswered, KIND_LOGIC, logMarkdown, newTiming, placeItem, progress,
  readInterview, recordActivity, removeAdded, renderableNatively, summaryEdits, togglePick, unplaced, useRecommendation,
  type Draft, type InterviewQuestion
} from './interview-model';
import { KIND_COMPONENTS } from './kinds';
import { nativeAppFor } from '../surface-apps';

const q = (over: Record<string, unknown>): InterviewQuestion =>
  readInterview({ questions: [{ id: 'q1', title: 'Q', ...over }] }).questions[0];
const init = (question: InterviewQuestion): Draft => KIND_LOGIC[question.kind].init(question);
const opts = (...ids: string[]) => ids.map((id) => ({ id, label: id.toUpperCase() }));

describe('the kind tables', () => {
  it('every kind with logic has a component, and every component has logic', () => {
    expect(Object.keys(KIND_COMPONENTS).sort()).toEqual(Object.keys(KIND_LOGIC).sort());
  });

  it('the kinds are the ones beaglectl validates', () => {
    expect(Object.keys(KIND_LOGIC).sort()).toEqual(['buckets', 'choice', 'confirm', 'multi', 'pickorder', 'rank', 'scale', 'text']);
  });
});

describe('native or page', () => {
  const frame = (data: Record<string, unknown>) => ({ kind: 'frame' as const, data });

  it('draws an interview natively when it knows every kind', () => {
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', questions: [{ id: 'a', title: 'A', kind: 'buckets' }] }))).not.toBeNull();
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', status: 'done', questions: [] }))).not.toBeNull();
  });

  it('falls back to the page for a kind this build does not know, another app, or no app', () => {
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', questions: [{ id: 'a', title: 'A', kind: 'statechart' }] }))).toBeNull();
    expect(nativeAppFor(frame({ app: 'beagle-docs/1' }))).toBeNull();
    expect(nativeAppFor(frame({ html: '<p>hi</p>' }))).toBeNull();
    expect(nativeAppFor(frame({ app: 'toString' }))).toBeNull();
    expect(nativeAppFor({ kind: 'markdown', data: { app: 'beagle-interview/1' } })).toBeNull();
    expect(renderableNatively({ app: 'beagle-interview/1', questions: [{ id: 'a', title: 'A', kind: 7 }] })).toBe(false);
  });
});

describe('readInterview', () => {
  it('drops malformed questions, options and history instead of drawing them', () => {
    const d = readInterview({
      round: 2, status: 'asking', title: 'T',
      questions: [{ id: 'a', title: 'A', kind: 'choice', options: [{ id: 'x', label: 'X' }, { id: 1 }, null] }, { title: 'no id' }, 'junk'],
      history: [{ id: 'h', title: 'H', answer: 'yes', accepted: true }, { id: 'bad' }]
    });
    expect(d.questions).toHaveLength(1);
    expect(d.questions[0].options).toEqual([{ id: 'x', label: 'X', detail: undefined, preview: undefined, previewMarkdown: undefined }]);
    expect(d.history).toEqual([{ round: undefined, id: 'h', title: 'H', answer: 'yes', accepted: true, note: undefined }]);
    expect(readInterview({ status: 'weird' }).status).toBe('');
  });
});

describe('answers, kind by kind, in the page\'s shape', () => {
  it('choice: a choice, or something else in the user\'s words', () => {
    const question = q({ kind: 'choice', options: opts('a', 'b') });
    const d = init(question);
    expect(isAnswered(question, d)).toBe(false);
    d.choice = 'other';
    expect(isAnswered(question, d)).toBe(false);
    d.other = '  mine ';
    expect(collectAnswers([question], { q1: d }, undefined)).toEqual({ q1: { choice: 'other', other: 'mine', seconds: 0 } });
  });

  it('multi: the choices, plus anything typed', () => {
    const question = q({ kind: 'multi', options: opts('a', 'b'), recommended: ['b'] });
    const d = init(question);
    useRecommendation(question, d);
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ choices: ['b'], seconds: 0 });
  });

  it('rank: the whole order and the items the user added', () => {
    const question = q({ kind: 'rank', options: opts('a', 'b') });
    const d = init(question);
    expect(d.order).toEqual(['a', 'b']);
    expect(addItem(d, '  tea ')).toBe('added-1');
    expect(addItem(d, '   ')).toBeNull();
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({
      order: ['a', 'b', 'added-1'], added: [{ id: 'added-1', label: 'tea' }], seconds: 0
    });
    removeAdded(d, 'added-1');
    expect(d.order).toEqual(['a', 'b']);
  });

  it('pickorder: only the chosen, in order, never more than max', () => {
    const question = q({ kind: 'pickorder', options: opts('a', 'b', 'c'), min: 2, max: 2 });
    const d = init(question);
    togglePick(question, d, 'c');
    expect(isAnswered(question, d)).toBe(false); // fewer than min
    togglePick(question, d, 'a');
    togglePick(question, d, 'b'); // over max: refused
    expect(d.order).toEqual(['c', 'a']);
    togglePick(question, d, 'c');
    expect(d.order).toEqual(['a']);
    togglePick(question, d, 'b');
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ order: ['a', 'b'], seconds: 0 });
  });

  it('buckets: each column\'s items, the user\'s own included; the rest unplaced', () => {
    const question = q({ kind: 'buckets', options: opts('a', 'b', 'c'), buckets: [{ id: 'must', label: 'Must' }, { id: 'wont', label: "Won't" }] });
    const d = init(question);
    expect(d.buckets).toEqual({ must: [], wont: [] });
    expect(isAnswered(question, d)).toBe(false);
    placeItem(d, 'a', 'must');
    placeItem(d, 'b', 'must', 0);
    placeItem(d, 'b', 'wont');
    const mine = addItem(d, 'dark mode', 'must')!;
    const loose = addItem(d, 'later', null)!;
    expect(unplaced(question, d)).toEqual(['c', loose]);
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({
      buckets: { must: ['a', mine], wont: ['b'] },
      added: [{ id: mine, label: 'dark mode' }, { id: loose, label: 'later' }],
      seconds: 0
    });
    placeItem(d, 'a', null);
    expect(unplaced(question, d)).toContain('a');
  });

  it('buckets: the recommendation is a map of column to items', () => {
    const question = q({ kind: 'buckets', options: opts('a', 'b'), buckets: [{ id: 'm', label: 'M' }], recommended: { m: ['b'] } });
    const d = init(question);
    useRecommendation(question, d);
    expect(d.buckets).toEqual({ m: ['b'] });
  });

  it('"You decide" and the note go whatever the kind', () => {
    const question = q({ kind: 'scale', min: 0, max: 5 });
    const d: Draft = { ...init(question), delegated: true, note: ' either way ' };
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ delegated: true, note: 'either way', seconds: 0 });
  });
});

describe('Send what I\'ve answered', () => {
  const choice = q({ kind: 'choice', options: opts('a') });
  const scale = { ...q({ kind: 'scale', min: 0, max: 10 }), id: 'q2' };
  const text = { ...q({ kind: 'text' }), id: 'q3' };

  it('sends the unanswered as skipped, and a slider nobody moved too', () => {
    const drafts = { q1: { choice: 'a', touched: true }, q2: init(scale), q3: { text: '', note: 'later' } };
    expect(collectAnswers([choice, scale, text], drafts, undefined, true)).toEqual({
      q1: { choice: 'a', seconds: 0 },
      q2: { skipped: true, seconds: 0 },
      q3: { skipped: true, note: 'later', seconds: 0 }
    });
  });

  it('a full send never skips', () => {
    const drafts = { q1: { choice: 'a' }, q2: init(scale), q3: { text: 'x' } };
    expect(Object.values(collectAnswers([choice, scale, text], drafts, undefined)).some((a) => 'skipped' in a)).toBe(false);
  });

  it('progress counts what a partial send would send', () => {
    const p = progress([choice, scale, text], { q1: { choice: 'a', touched: true }, q2: init(scale), q3: {} });
    expect(p).toEqual({ answered: 2, touched: 1, total: 3, complete: false });
  });
});

describe('time spent per question', () => {
  it('credits each interaction with the gap before it, capped, from when the round was shown', () => {
    const t = newTiming(1_000);
    recordActivity(t, 'a', 11_000); // 10s reading and answering a
    recordActivity(t, 'a', 12_000);
    recordActivity(t, 'b', 20_000); // 8s on b
    recordActivity(t, 'b', 20_000 + 10 * 60_000); // came back from lunch: capped
    expect(t.ms.a).toBe(11_000);
    expect(t.ms.b).toBe(8_000 + IDLE_CAP_MS);
    const question = q({ kind: 'text' });
    expect(collectAnswers([{ ...question, id: 'a' }], { a: { text: 'x' } }, t).a.seconds).toBe(11);
  });
});

describe('summary and log', () => {
  it('sends only the lines the user changed', () => {
    const items = [{ id: 's1', text: 'Use Go' }, { id: 's2', text: 'Ship Friday' }];
    expect(summaryEdits(items, { s1: 'Use Go ', s2: 'Ship Monday' })).toEqual([{ id: 's2', from: 'Ship Friday', to: 'Ship Monday' }]);
  });

  it('copies the decisions as markdown', () => {
    expect(logMarkdown('Plan', [{ id: 'a', title: 'DB', answer: 'Postgres', accepted: true, note: 'fine' }]))
      .toBe('# Plan\n\n1. **DB**: Postgres (recommended)\n   fine\n');
  });
});

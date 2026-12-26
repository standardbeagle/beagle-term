import { describe, it, expect } from 'vitest';
import {
  addItem, annotate, annotationAt, closingField, collectAnswers, confirmChart, correct, correctionText, takeBranch, walkTree, IDLE_CAP_MS, isAnswered, KIND_LOGIC, logMarkdown, newTiming, placeItem, progress, progressText,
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

  it('the kinds are the ones bctl validates', () => {
    expect(Object.keys(KIND_LOGIC).sort()).toEqual(['buckets', 'chart', 'choice', 'confirm', 'multi', 'pickorder', 'rank', 'scale', 'sketch', 'statechart', 'text', 'tree']);
  });
});

describe('native or page', () => {
  const frame = (data: Record<string, unknown>) => ({ kind: 'frame' as const, data });

  it('draws an interview natively when it knows every kind', () => {
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', questions: [{ id: 'a', title: 'A', kind: 'buckets' }] }))).not.toBeNull();
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', status: 'done', questions: [] }))).not.toBeNull();
  });

  it('falls back to the page for a kind this build does not know, another app, or no app', () => {
    expect(nativeAppFor(frame({ app: 'beagle-interview/1', questions: [{ id: 'a', title: 'A', kind: 'hologram' }] }))).toBeNull();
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
    expect(p).toEqual({ answered: 2, preselected: 0, total: 3, complete: false, partial: true });
  });

  it('an optional question is never left to do, and left empty it is settled, not skipped', () => {
    const more = { ...text, required: false };
    const slider = { ...scale, required: false };
    const drafts = { q1: { choice: 'a', touched: true }, q2: init(slider), q3: { text: '  ', touched: true } };
    expect(progress([choice, slider, more], drafts)).toEqual({ answered: 1, preselected: 0, total: 1, complete: true, partial: false });
    for (const partial of [false, true])
      expect(collectAnswers([choice, slider, more], drafts, undefined, partial)).toEqual({
        q1: { choice: 'a', seconds: 0 }, q2: { leftEmpty: true, seconds: 0 }, q3: { leftEmpty: true, seconds: 0 }
      });
    // What the user did answer goes as ever.
    expect(collectAnswers([choice, slider, more], { ...drafts, q2: { value: 0, touched: true }, q3: { text: 'x' } }, undefined))
      .toMatchObject({ q2: { value: 0 }, q3: { text: 'x' } });
  });

  it('what is begun on an optional question is sent, not called empty', () => {
    const begun: Array<[InterviewQuestion, Draft, Record<string, unknown>]> = [
      [q({ kind: 'chart' }), { annotations: [{ series: 's', from: 1, tag: 'why' }] }, { annotations: [{ series: 's', from: 1, tag: 'why' }] }],
      [q({ kind: 'tree', tree: { id: 'n', title: 'N', branches: [{ id: 'b', label: 'B', next: { id: 'm', title: 'M', branches: [{ id: 'c', label: 'C' }] } }] } }),
        { path: ['b'] }, { path: ['b'] }],
      [q({ kind: 'pickorder', options: opts('a', 'b', 'c'), min: 2 }), { order: ['c'] }, { order: ['c'] }]
    ];
    for (const [question, d, sent] of begun)
      for (const partial of [false, true]) {
        const optional = { ...question, required: false };
        expect(collectAnswers([optional], { q1: { ...init(question), ...d, touched: true } }, undefined, partial).q1).toMatchObject(sent);
        expect(collectAnswers([optional], { q1: init(question) }, undefined, partial).q1).toEqual({ leftEmpty: true, seconds: 0 });
      }
  });

  it('a recommendation nobody touched is chosen, not answered', () => {
    expect(progressText({ answered: 1, preselected: 1, total: 1 })).toBe('1 recommended answer chosen');
    expect(progressText({ answered: 3, preselected: 2, total: 3 })).toBe('1 of 3 answered, 2 recommended answers chosen');
    expect(progressText({ answered: 1, preselected: 0, total: 2 })).toBe('1 of 2 answered');
    const q = { ...choice, recommended: 'a' } as typeof choice;
    expect(progress([q], { q1: { choice: 'a' } })).toMatchObject({ answered: 1, complete: true });
    expect(progress([q], { q1: { choice: 'a', touched: true } })).toMatchObject({ answered: 1, preselected: 0 });
  });

  it('an answered optional question can be sent before the required ones', () => {
    expect(progress([choice, { ...text, required: false }], { q1: {}, q3: { text: 'x', touched: true } }))
      .toEqual({ answered: 0, preselected: 0, total: 1, complete: false, partial: true });
  });

  it('the quiet last field is an optional last text question with nothing but its title', () => {
    const more = { ...text, required: false };
    expect(closingField([choice, more])).toBe(more);
    expect(closingField([choice, text])).toBeNull();
    expect(closingField([more, choice])).toBeNull();
    expect(closingField([choice, { ...more, body: 'Read this first' }])).toBeNull();
    expect(closingField([choice, { ...scale, required: false }])).toBeNull();
    expect(closingField([])).toBeNull();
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

describe('statechart', () => {
  const question = q({
    kind: 'statechart',
    states: [{ id: 'q', label: 'Queued', initial: true }, { id: 'r', label: 'Running' }, { id: 'd', label: 'Done', final: true }],
    arrows: [{ id: 'a1', from: 'q', to: 'r', label: 'picked' }, { id: 'a2', from: 'r', to: 'd', breaks: 'locks' }, { id: 'bad', from: 'q', to: 'nowhere' }]
  });

  it('reads states and arrows, dropping an arrow to a state that is not there', () => {
    expect(question.states.map((s) => s.id)).toEqual(['q', 'r', 'd']);
    expect(question.arrows.map((a) => a.id)).toEqual(['a1', 'a2']);
    expect(question.arrows[1].breaks).toBe('locks');
  });

  it('confirmed as drawn, or corrected; a correction undoes a confirmation', () => {
    const d = init(question);
    expect(isAnswered(question, d)).toBe(false);
    confirmChart(d);
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ confirmed: true, corrections: [], seconds: 0 });
    correct(d, { op: 'rename', target: 'state', id: 'r', to: 'Working' });
    correct(d, { op: 'rename', target: 'state', id: 'r', to: 'Busy' }); // replaces the first rename
    correct(d, { op: 'add', from: 'r', to: 'q', label: 'lost' });
    const a = collectAnswers([question], { q1: d }, undefined).q1;
    expect(a).toEqual({ confirmed: false, corrections: [
      { op: 'rename', target: 'state', id: 'r', to: 'Busy' }, { op: 'add', from: 'r', to: 'q', label: 'lost' }
    ], seconds: 0 });
    expect(correctionText(question, d.corrections![1])).toBe('add arrow Running → Queued (lost)');
    expect(correctionText(question, { op: 'wrong', target: 'arrow', id: 'a1', note: 'no' })).toBe('arrow Queued → Running (picked) is wrong: no');
  });
});

describe('tree', () => {
  const question = q({
    kind: 'tree',
    tree: { id: 'n1', title: 'Old events?', recommended: 'yes', branches: [
      { id: 'yes', label: 'Yes', next: { id: 'n2', title: 'By what?', recommended: 'time', branches: [
        { id: 'time', label: 'Time', outcome: 'SQLite' }, { id: 'text', label: 'Text', outcome: 'FTS' }] } },
      { id: 'no', label: 'No', outcome: 'JSONL' }] },
    recommended: ['yes', 'time']
  });

  it('walks to an outcome; changing an early step drops the later ones', () => {
    const d = init(question);
    takeBranch(d, 0, 'yes');
    expect(isAnswered(question, d)).toBe(false);
    expect(walkTree(question, d.path!).steps.map((s) => s.node.id)).toEqual(['n1', 'n2']);
    takeBranch(d, 1, 'text');
    expect(walkTree(question, d.path!)).toMatchObject({ complete: true, outcome: 'FTS' });
    takeBranch(d, 0, 'no');
    expect(d.path).toEqual(['no']);
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ path: ['no'], seconds: 0 });
  });

  it('the recommendation is the recommended path', () => {
    const d = init(question);
    useRecommendation(question, d);
    expect(walkTree(question, d.path!)).toMatchObject({ complete: true, outcome: 'SQLite' });
  });
});

describe('chart', () => {
  const question = q({
    kind: 'chart',
    chart: { type: 'line', categories: ['Mon', 'Tue', 'Wed'], series: [{ id: 'cpu', label: 'CPU', values: [1, null, 'x'] }] }
  });

  it('reads the chart, a value that is no number as a gap', () => {
    expect(question.chart).toMatchObject({ type: 'line', series: [{ id: 'cpu', values: [1, null, null] }] });
  });

  it('a verdict answers it; annotations name a series and a point or a range', () => {
    const d = init(question);
    expect(isAnswered(question, d)).toBe(false);
    expect(annotate(question, d, { series: 'cpu', from: 0, to: 2, tag: 'why', note: '  odd ' })).toBe(true);
    expect(annotate(question, d, { series: 'mem', from: 0, tag: 'why' })).toBe(false);
    expect(annotate(question, d, { series: 'cpu', from: 9, tag: 'why' })).toBe(false);
    expect(annotate(question, d, { series: 'cpu', from: 1, to: 0, tag: 'wrong' })).toBe(true); // a backwards range is a point
    expect(annotationAt(question, d.annotations![0])).toBe('Mon–Wed');
    d.verdict = 'off';
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({
      verdict: 'off', annotations: [{ series: 'cpu', from: 0, to: 2, tag: 'why', note: 'odd' }, { series: 'cpu', from: 1, tag: 'wrong' }], seconds: 0
    });
  });
});

describe('sketch', () => {
  it('a drawing, a recording or typed words answer it; only the words are collected here', () => {
    const question = q({ kind: 'sketch', voice: false });
    expect(question.voice).toBe(false);
    const d = init(question);
    expect(isAnswered(question, d)).toBe(false);
    d.strokes = [{ color: '#000', width: 3, pts: [1, 2, 3, 4] }];
    expect(isAnswered(question, d)).toBe(true);
    d.text = ' a header ';
    expect(collectAnswers([question], { q1: d }, undefined).q1).toEqual({ text: 'a header', seconds: 0 });
  });
});

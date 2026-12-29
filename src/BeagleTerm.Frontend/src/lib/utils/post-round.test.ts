// @vitest-environment jsdom
import { describe, expect, it } from 'vitest';
import {
  againstLabel, canSubmit, carryDrafts, collectRoundAnswers, defaultsText, expiresIn, initialDrafts, moveRank, parseRound,
  parseRoundDiff, roundEnding, roundFingerprint, toggleChoice
} from './post-round';
import { renderNoticeMarkdown } from './markdown';

const wire = {
  protocol: 'question',
  id: 'q_abcdefghijklmnop',
  state: 'open',
  app: 'deploy',
  expiresAt: '2026-12-06T15:10:00Z',
  questions: [
    { id: 'env', kind: 'choice', prompt: 'Where?', options: [{ id: 'staging', label: 'Staging' }, { id: 'prod', label: 'Production' }],
      recommended: ['staging'], freeText: true, required: true, default: ['staging'] },
    { id: 'notes', kind: 'text', prompt: 'Notes', options: [], required: false },
    { id: 'order', kind: 'beagleterm.rank', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }], required: true }
  ]
};

describe('post-round', () => {
  it('reads the wire and refuses what is not a round', () => {
    const r = parseRound(wire)!;
    expect(r.questions).toHaveLength(3);
    expect(r.questions[0].default).toEqual(['staging']);
    expect(parseRound({ protocol: 'nope', id: 'x' })).toBeNull();
    expect(parseRound(null)).toBeNull();
  });

  it('keeps the line that says why a question is asked', () => {
    const [first, second] = parseRound({ ...wire, questions: [{ ...wire.questions[0], why: 'Staging is a copy' }, wire.questions[1]] })!.questions;
    expect([first.why, second.why]).toEqual(['Staging is a copy', undefined]);
  });

  it('says of a plan\'s round that the plan moved on, not that a program withdrew it', () => {
    expect(roundEnding(parseRound({ ...wire, state: 'withdrawn', bind: 'item' })!)).toBe('The plan has changed or ended since, so this needs no answer any more.');
    expect(roundEnding(parseRound({ ...wire, state: 'withdrawn', bind: 'process' })!)).toBe('deploy withdrew this.');
  });

  it('never preselects the recommendation, and a rank starts in the given order', () => {
    const d = initialDrafts(parseRound(wire)!);
    expect(d.env.choices).toEqual([]);
    expect(d.order.choices).toEqual(['a', 'b']);
  });

  it('sends exactly what the user chose, leaving skipped optional questions out', () => {
    const r = parseRound(wire)!;
    let d = initialDrafts(r);
    expect(canSubmit(r, d)).toBe(false);
    d = { ...d, env: toggleChoice(r.questions[0], d.env, 'prod'), order: moveRank(d.order, 1, 0) };
    expect(canSubmit(r, d)).toBe(true);
    expect(collectRoundAnswers(r, d)).toEqual({ env: { choices: ['prod'], text: null }, order: { choices: ['b', 'a'], text: null } });
  });

  it('sends no optional ranking the user left as it was given', () => {
    const r = parseRound({ ...wire, questions: [{ ...wire.questions[2], required: false }] })!;
    const d = initialDrafts(r);
    expect(collectRoundAnswers(r, d)).toEqual({});
    expect(collectRoundAnswers(r, { order: moveRank(d.order, 1, 0) })).toEqual({ order: { choices: ['b', 'a'], text: null } });
    // The program changed its order: the ranking follows, and is still nobody's answer.
    const turned = parseRound({ ...wire, questions: [{ ...wire.questions[2], required: false, options: [{ id: 'b', label: 'B' }, { id: 'a', label: 'A' }] }] })!;
    expect(collectRoundAnswers(turned, carryDrafts(d, r, turned))).toEqual({});
  });

  it('drops words whose field an update took away, and notices an update of the text above the questions', () => {
    const r = parseRound(wire)!;
    const [env] = wire.questions;
    const closed = parseRound({ ...wire, questions: [{ ...env, freeText: false }] })!;
    expect(carryDrafts({ ...initialDrafts(r), env: { choices: ['prod'], text: 'at noon' } }, r, closed).env).toEqual({ choices: ['prod'], text: '' });
    expect(roundFingerprint({ title: 'Deploy', body: 'to staging' }, r)).not.toBe(roundFingerprint({ title: 'Deploy', body: 'to production' }, r));
  });

  it('sends what the user wrote with the option they chose, or alone', () => {
    const r = parseRound(wire)!;
    const [env] = r.questions;
    const written = { ...initialDrafts(r), env: { choices: [], text: 'after lunch' } };
    expect(collectRoundAnswers(r, written).env).toEqual({ choices: [], text: 'after lunch' });
    expect(collectRoundAnswers(r, { ...written, env: toggleChoice(env, written.env, 'prod') }).env).toEqual({ choices: ['prod'], text: 'after lunch' });
  });

  it('keeps work across an update only for the same question id and kind, and only options that still exist', () => {
    const r = parseRound(wire)!;
    const d = { ...initialDrafts(r), env: { choices: ['prod'], text: 'x' } };
    const updated = parseRound({ ...wire, questions: [{ ...wire.questions[0], options: [{ id: 'staging', label: 'Staging' }] }] })!;
    expect(carryDrafts(d, r, updated).env).toEqual({ choices: [], text: 'x' });
    const rekinded = parseRound({ ...wire, questions: [{ ...wire.questions[0], kind: 'multi' }] })!;
    expect(carryDrafts(d, r, rekinded).env).toEqual({ choices: [], text: '' });
  });

  it('shows the countdown and the program default in labels', () => {
    const r = parseRound(wire)!;
    expect(expiresIn(r.expiresAt, Date.parse('2026-12-06T15:00:00Z'))).toBe('10 minutes');
    expect(expiresIn(r.expiresAt, Date.parse('2026-12-06T15:11:00Z'))).toBeNull();
    expect(defaultsText(r)).toBe('Where?: Staging');
  });

  it('a body that must not fetch keeps inline images and drops https ones', () => {
    const md = '![a](https://tracker.example/pixel.png) ![b](data:image/png;base64,iVBORw0KGgo=)';
    const quiet = renderNoticeMarkdown(md, { remoteImages: false });
    expect(quiet).not.toContain('src="https://tracker.example');
    expect(quiet).toContain('data:image/png');
    expect(renderNoticeMarkdown(md)).toContain('src="https://tracker.example/pixel.png"');
  });

  it('reads a diff offer: its view and what it compares against', () => {
    const git = parseRound({ protocol: 'offer', id: 'e_x', path: '/w/a.md', view: 'diff', against: { git: 'HEAD~1' } })!;
    expect(git.view).toBe('diff');
    expect(againstLabel(git)).toBe('revision HEAD~1');
    const path = parseRound({ protocol: 'offer', id: 'e_y', path: '/w/a.md', view: 'diff', against: { path: '/w/b.md' } })!;
    expect(againstLabel(path)).toBe('/w/b.md');
    const file = parseRound({ protocol: 'offer', id: 'e_z', path: '/w/a.md', view: 'weird', against: 5 })!;
    expect([file.view, file.against]).toEqual(['file', null]);
  });

  it('reads both sides of a diff, the other one possibly absent, and refuses a reply without the file', () => {
    const d = parseRoundDiff({ path: '/w/a.md', left: { label: 'a.md @ HEAD', content: null }, right: { label: '/w/a.md', content: 'x' }, line: 2 })!;
    expect(d.left.content).toBeNull();
    expect(d.right.content).toBe('x');
    expect(d.line).toBe(2);
    expect(parseRoundDiff({ path: '/w/a.md', left: { label: 'l', content: 'a' }, right: { label: 'r', content: null } })).toBeNull();
    expect(parseRoundDiff(null)).toBeNull();
  });
});

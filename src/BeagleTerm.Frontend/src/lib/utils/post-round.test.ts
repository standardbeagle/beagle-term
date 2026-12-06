// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import {
  canSubmit, carryDrafts, collectRoundAnswers, defaultsText, expiresIn, initialDrafts, moveRank, parseRound, toggleChoice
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
});

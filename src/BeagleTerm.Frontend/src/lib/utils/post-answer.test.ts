import { describe, expect, it } from 'vitest';
import { acceptedWord, answerSummary, awaitsWord, choicesOfDraft, choicesWhileWriting, closedWord, unsentWord, draftOfChoices, initialChoices, interviewQuestionOf, surfaceAnswerActions, takesOwnWords, textOf, formAnswer } from './post-answer';
import { parsePost, type Post } from '$lib/stores/posts.svelte';

const base = (extra: Record<string, unknown> = {}): Post =>
  parsePost({ id: 'n-1', projectKey: 'folder:/w/app', title: 'Which database?', kind: 'action', ...extra }, 'local', 'sm-1')!;

const question = {
  options: [{ id: 'pg', label: 'Postgres', detail: 'what prod runs' }, { id: 'sqlite', label: 'SQLite' }],
  recommended: ['pg'],
  multiple: false,
  freeText: true
};

describe('a press that was accepted', () => {
  const actions = [{ id: 'ok', label: 'Approve', effect: 'event' }, { id: 'log', label: 'Show log', effect: 'open-file:/tmp/a.log' }];
  const pressed = (actionId: string, said?: string) => ({ actionId, at: '2026-12-01T09:00:00Z', said });

  it('is said in the words of the daemon that did it, else by who was told', () => {
    expect(acceptedWord(base({ actions }))).toBeNull();
    expect(acceptedWord(base({ actions, pressed: pressed('ok', 'Trusted: app.') }))).toBe('Trusted: app.');
    expect(acceptedWord(base({ actions, from: { processId: 'p', name: 'claude' }, pressed: pressed('ok') }))).toBe('Sent to claude: Approve.');
    expect(acceptedWord(base({ actions, from: { processId: null, name: 'BeagleTerm' }, pressed: pressed('ok') }))).toBe('Sent: Approve.');
  });

  it('is not said for a button that opens a file: that shows for itself', () => {
    expect(acceptedWord(base({ actions, pressed: pressed('log') }))).toBeNull();
  });

  it("takes the question's text away once the daemon did what it asked, and only then", () => {
    const body = 'It is **ignored until you trust it**.';
    expect(textOf(base({ actions, body }))).toBe(body);
    expect(textOf(base({ actions, body, pressed: pressed('ok') }))).toBe(body);
    expect(textOf(base({ actions, body, pressed: pressed('ok', 'Trusted: app.') }))).toBeNull();
  });
});

describe('post answers', () => {
  it('a notice from a daemon before posts parses as an open post that asks nothing', () => {
    const p = base();
    expect(p.state).toBe('open');
    expect(p.question).toBeNull();
    expect(p.surface).toBeNull();
    expect(p.answerable).toBe(false);
  });

  it('starts from the recommendation, one option unless several may be chosen', () => {
    expect(initialChoices(base({ question }).question)).toEqual(['pg']);
    expect(initialChoices(base({ question: { ...question, recommended: ['pg', 'sqlite'] } }).question)).toEqual(['pg']);
    expect(initialChoices(base({ question: { ...question, multiple: true, recommended: ['pg', 'sqlite', 'nope'] } }).question)).toEqual(['pg', 'sqlite']);
  });

  it('words sent alone go with no option: the untouched recommendation is taken off as the first is written', () => {
    const q = base({ question }).question;
    expect(choicesWhileWriting(q, ['pg'], '', 'neither', false)).toEqual([]);
    expect(choicesWhileWriting(q, [], 'n', 'neither', false)).toEqual([]);
    expect(choicesWhileWriting(q, [], 'n', '', false)).toEqual(['pg']); // and back when the field is empty again
    expect(choicesWhileWriting(q, ['sqlite'], '', 'and WAL', true)).toEqual(['sqlite']); // what the user chose stays
    expect(choicesWhileWriting(q, ['pg'], '', 'after lunch', true)).toEqual(['pg']); // the recommended one too
    expect(choicesWhileWriting(q, [], 'n', '', true)).toEqual([]);
    expect(choicesWhileWriting(base({ question: { ...question, recommended: [] } }).question, [], '', 'x', false)).toEqual([]);
  });

  it('knows a surface that ends with the own-words field by its form, and no other kind', () => {
    const form = (...names: unknown[]) => ({ kind: 'form', data: { fields: names.map((name) => ({ name })) } });
    expect(takesOwnWords(form('host', 'comment'))).toBe(true);
    expect(takesOwnWords(form('host'))).toBe(false);
    expect(takesOwnWords({ ...form('comment'), kind: 'frame' })).toBe(true); // a page with the field under it
    expect(takesOwnWords({ kind: 'form', data: { fields: [null] } })).toBe(false);
    expect(takesOwnWords({ kind: 'form', data: {} })).toBe(false);
    expect(takesOwnWords({ kind: 'table', data: { fields: [{ name: 'comment' }] } })).toBe(false);
    expect(takesOwnWords({ kind: 'form', data: null })).toBe(false);
    expect(takesOwnWords(null)).toBe(false);
  });

  it('sends the words alone without the choices a form came filled in with', () => {
    const form = { kind: 'form', data: { fields: [{ name: 'region' }, { name: 'comment' }] } };
    const filled = { region: 'eu', comment: 'neither' };
    expect(formAnswer(form, 'own-words', filled)).toEqual({ comment: 'neither' });
    expect(formAnswer(form, 'approve', filled)).toEqual(filled);
    // An asker's own action of that name, on a form without the field.
    expect(formAnswer({ kind: 'form', data: { fields: [{ name: 'region' }] } }, 'own-words', { region: 'eu' })).toEqual({ region: 'eu' });
  });

  it('says what was answered and how it reached the agent', () => {
    const p = base({ question, state: 'answered', answer: { choices: ['pg'], text: 'with pgvector', via: 'event', at: 'x' } });
    expect(answerSummary(p)).toBe('You answered: Postgres — “with pgvector” (delivered).');
    const reply = base({ state: 'answered', answer: { choices: [], text: 'yes', via: 'mailbox', at: 'x' } });
    expect(answerSummary(reply)).toBe('You answered: “yes” (sent to its mailbox).');
    const surface = base({ state: 'answered', surface: { id: 'plan', actions: [] }, answer: { actionId: 'reject', choices: [], label: 'Request changes', via: 'event', at: 'x' } });
    expect(answerSummary(surface)).toBe('You answered: Request changes (delivered).');
  });

  it('never says delivered for an answer the asker never received', () => {
    const p = base({ question, state: 'answered', answer: { choices: ['pg'], via: 'event', at: 'x', neverHeard: true } });
    expect(p.answer?.neverHeard).toBe(true);
    expect(answerSummary(p)).toBe('You answered: Postgres (never received: its terminal ended first).');
    expect(answerSummary({ ...p, handed: { itemId: 'bl_1', title: 'Move the data' } }))
      .toBe('You answered: Postgres (its agent had ended; passed on to the backlog item “Move the data”).');
  });

  it('says why an unanswered question is closed', () => {
    expect(closedWord(base({ question, state: 'dismissed' }))).toBe('Dismissed without an answer.');
    expect(closedWord(base({ question, state: 'withdrawn' }))).toBe('Withdrawn by the agent that asked.');
    expect(closedWord(base({ question, resolved: { reason: 'poster-gone', at: 'x' } }))).toMatch(/nobody is left/);
    expect(unsentWord(base({ question, answerable: true }))).toBeNull();
    expect(unsentWord(base({ question, answerable: false }))).toMatch(/^Not sent: its terminal ended/);
    expect(unsentWord(base({ question, answerable: false, resolved: { reason: 'answered', at: 'x' } }))).toBe('Not sent: this no longer takes a reply.');
    expect(unsentWord(base({ question, answerable: false, state: 'dismissed' }))).toBeNull();
    expect(unsentWord({ ...base({ question, answerable: false }), answerWaits: true })).toBeNull();
    expect(closedWord(base())).toBeNull();
  });

  it('says who will hear an answer to a question whose agent has ended', () => {
    expect(awaitsWord(base({ question, answerable: true, awaitsResume: true }))).toMatch(/kept/);
    expect(awaitsWord(base({ question, answerable: true, awaitsResume: true, handsOn: true }))).toMatch(/goes on to its backlog item/);
    expect(awaitsWord(base({ question, answerable: true }))).toBeNull();
    expect(awaitsWord(base({ question, answerable: false, awaitsResume: true }))).toBeNull();
  });

  it('a surface post answers with its event actions only', () => {
    const p = base({
      surface: {
        id: 'plan',
        actions: [
          { id: 'approve', label: 'Approve', style: 'primary', effect: { type: 'event' } },
          { id: 'docs', label: 'Docs', effect: { type: 'open-url', target: 'https://x' } }
        ]
      }
    });
    expect(surfaceAnswerActions(p)).toEqual([{ id: 'approve', label: 'Approve', style: 'primary' }]);
  });
});

describe('a post question drawn by the interview\'s option cards', () => {
  it('maps the options, the recommendation and a preview, and offers no second free-text box', () => {
    const withPreview = { ...question, options: [{ ...question.options[0], preview: '<b>mock</b>' }, question.options[1]] };
    const q = interviewQuestionOf(base({ question: withPreview }), 'Which database?')!;
    expect(q).toMatchObject({ kind: 'choice', title: 'Which database?', recommended: 'pg', allowOther: false });
    expect(q.options).toEqual([
      { id: 'pg', label: 'Postgres', detail: 'what prod runs', preview: '<b>mock</b>' },
      { id: 'sqlite', label: 'SQLite' }
    ]);
  });

  it('a multiple-choice question is multi with every recommendation; no options is no cards', () => {
    const q = interviewQuestionOf(base({ question: { ...question, multiple: true, recommended: ['pg', 'sqlite', 'gone'] } }), 't')!;
    expect(q).toMatchObject({ kind: 'multi', recommended: ['pg', 'sqlite'] });
    expect(interviewQuestionOf(base({ question: { ...question, options: [] } }), 't')).toBeNull();
    expect(interviewQuestionOf(base(), 't')).toBeNull();
  });

  it('carries choices to a draft and back', () => {
    expect(choicesOfDraft(draftOfChoices(['pg'], false), false)).toEqual(['pg']);
    expect(choicesOfDraft(draftOfChoices(['pg', 'sqlite'], true), true)).toEqual(['pg', 'sqlite']);
    expect(choicesOfDraft(draftOfChoices([], false), false)).toEqual([]);
    expect(choicesOfDraft({ choice: 'other' }, false)).toEqual([]);
  });
});

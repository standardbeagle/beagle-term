import { describe, expect, it } from 'vitest';
import { answerSummary, awaitsWord, choicesOfDraft, closedWord, unsentWord, draftOfChoices, initialChoices, interviewQuestionOf, surfaceAnswerActions } from './post-answer';
import { parsePost, type Post } from '$lib/stores/posts.svelte';

const base = (extra: Record<string, unknown> = {}): Post =>
  parsePost({ id: 'n-1', projectKey: 'folder:/w/app', title: 'Which database?', kind: 'action', ...extra }, 'local', 'sm-1')!;

const question = {
  options: [{ id: 'pg', label: 'Postgres', detail: 'what prod runs' }, { id: 'sqlite', label: 'SQLite' }],
  recommended: ['pg'],
  multiple: false,
  freeText: true
};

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

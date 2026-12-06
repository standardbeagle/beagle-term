import { describe, expect, it } from 'vitest';
import { answerSummary, closedWord, initialChoices, surfaceAnswerActions } from './post-answer';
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

  it('says why an unanswered question is closed', () => {
    expect(closedWord(base({ question, state: 'dismissed' }))).toBe('Dismissed without an answer.');
    expect(closedWord(base({ question, state: 'withdrawn' }))).toBe('Withdrawn by the agent that asked.');
    expect(closedWord(base({ question, resolved: { reason: 'poster-gone', at: 'x' } }))).toMatch(/nobody is left/);
    expect(closedWord(base())).toBeNull();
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

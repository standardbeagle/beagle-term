/**
 * What a post's answer block shows, as pure functions over a post (PostCard renders them; the Inbox's
 * one-line rows use the same words). The daemon decides what a post is and whether it takes an answer;
 * these only phrase it.
 */
import type { Post, PostQuestion } from '$lib/stores/posts.svelte';
import { whereSettled } from '$lib/stores/post-model';
import type { Draft, InterviewQuestion } from '$lib/components/surfaces/interview/interview-model';

/** The choices an answer starts from: the poster's recommendation, so Answer alone accepts it. */
export function initialChoices(q: PostQuestion | null): string[] {
  if (!q) return [];
  const known = q.recommended.filter((id) => q.options.some((o) => o.id === id));
  return q.multiple ? known : known.slice(0, 1);
}

/**
 * The choices once the user writes in the question's own-words field. Words sent alone go with no option: a recommendation
 * nobody touched is taken off, in sight, as the first word is written, and is back when the field is empty again. What the
 * user chose (`chose`) stays, the recommended option too.
 */
export function choicesWhileWriting(q: PostQuestion | null, choices: string[], before: string, now: string, chose: boolean): string[] {
  const start = initialChoices(q);
  if (chose || !start.length || !before.trim() === !now.trim()) return choices;
  return now.trim() ? [] : start;
}

/** A surface post's actions the user answers with (its `event` ones; the window performs no other kind here). */
export function surfaceAnswerActions(p: Post): Array<{ id: string; label: string; style: string | null }> {
  return (p.surface?.actions ?? []).filter((a) => a.effect.type === 'event').map(({ id, label, style }) => ({ id, label, style }));
}

/** The name of the last field of an agent's question, for the user's own words (bctl's `ownWords`). */
export const OWN_WORDS = 'comment';

/** The answer the user's words are all of, by its own id: an asker's choice may be called `comment` (bctl's `ownWordsAlone`). */
export const OWN_WORDS_ALONE = 'own-words';

/** What goes with a press on a form, or on a page with fields under it: every field, or the words and nothing the user did not say when those are all of it. */
export const formAnswer = (s: Parameters<typeof takesOwnWords>[0], actionId: string, values: Record<string, unknown>): Record<string, unknown> =>
  actionId === OWN_WORDS_ALONE && takesOwnWords(s) ? { [OWN_WORDS]: values[OWN_WORDS] } : { ...values };

/** Whether a surface ends with the field for the user's own words. */
export function takesOwnWords(s: { kind: string; data: Record<string, unknown> | null } | null | undefined): boolean {
  return (s?.kind === 'form' || s?.kind === 'frame') && Array.isArray(s.data?.fields) && (s.data?.fields as Array<{ name?: unknown } | null>).some((f) => f?.name === OWN_WORDS);
}

/** What the user answered, in one line: the options, the button or the words. Empty when that says nothing (a round, a form). */
export function saidOf(p: Post): string {
  const a = p.answer;
  if (!a) return p.actions.find((x) => x.id === p.pressed?.actionId)?.label ?? '';
  const attached = Array.isArray(a.values?.attachedFiles) ? a.values.attachedFiles.length : 0;
  const picked = a.choices.map((c) => p.question?.options.find((o) => o.id === c)?.label ?? c);
  return [
    ...(picked.length ? [picked.join(', ')] : []),
    ...(a.label && !picked.length ? [a.label] : []),
    ...(a.text ? [`“${a.text.length > 120 ? `${a.text.slice(0, 119)}…` : a.text}”`] : []),
    ...(attached ? [attached === 1 ? '1 file' : `${attached} files`] : [])
  ].join(' — ');
}

/** Why an answer still waits, and what becomes of it. */
export const untakenWord = (p: Post): string => p.answer?.neverHeard ? 'Its agent ended before it read it.' : `${p.from.name ?? 'Its agent'} has not read it.`;

/** One line for how the user answered, or null while unanswered. */
export function answerSummary(p: Post): string | null {
  // A protocol round says how it ended itself (RoundCard).
  if (p.round) return p.handed ? `Your answer went on to the backlog item “${p.handed.title}”.` : null;
  const a = p.answer;
  if (!a) return null;
  const what = saidOf(p);
  // The daemon says when the asker ended for good before it heard the answer: never "delivered" then.
  const how = p.handed ? `its agent had ended; passed on to the backlog item “${p.handed.title}”` : a.neverHeard ? 'never received: its terminal ended first' : a.via === 'mailbox' ? 'sent to its mailbox' : 'delivered';
  // Where, when the daemon knows: the same post is shown in every window and on the phone.
  const where = whereSettled(p.resolved?.on);
  return `You answered${where ? ` ${where}` : ''}${what ? `: ${what}` : ''} (${how}).`;
}

/** How long a press that was accepted is said before its notice goes by itself. */
export const ACCEPTED_MS = 4000;

/**
 * That a press on a notice's button was accepted: the daemon's own words where it did what was asked (`pressed.said`), else who was
 * told. Null while nothing was pressed, and for a button that opens something, which shows for itself.
 */
export function acceptedWord(p: Pick<Post, 'pressed' | 'actions' | 'from'>): string | null {
  if (!p.pressed) return null;
  if (p.pressed.said) return p.pressed.said;
  const action = p.actions.find((a) => a.id === p.pressed!.actionId);
  if (!action || /^open-(file|panel):/.test(action.effect)) return null;
  return p.from.processId ? `Sent to ${p.from.name ?? p.from.agent ?? 'its terminal'}: ${action.label}.` : `Sent: ${action.label}.`;
}

/**
 * The text to read with a post. None once the daemon did what its own question asked: that text argues for a choice that is made
 * ("ignored until you trust it"), and `pressed.said` tells how things stand.
 */
export const textOf = (p: Pick<Post, 'body' | 'pressed'>): string | null => (p.pressed?.said ? null : p.body);

/** Said beside an open question whose agent has ended: an answer is worth giving, and who will hear it. */
export function awaitsWord(p: Post): string | null {
  if (p.answerable && p.handsOn) return 'Its agent has ended. Your answer goes on to its backlog item, or to a new one, and the next agent starts with it.';
  return p.answerable && p.awaitsResume ? 'Its agent has ended. Your answer is kept here, and an agent that resumes its conversation gets it.' : null;
}

/** Why a post that asked can no longer be answered, when it was not answered; null otherwise. */
export function closedWord(p: Post): string | null {
  if (p.round) return null;
  if (p.errand && p.resolved?.reason === 'done') return 'Done.';
  if (p.answer || (!p.question && !p.surface && !p.replyable && !p.resolved)) return null;
  if (p.state === 'dismissed') {
    const where = whereSettled(p.resolved?.on);
    return where ? `Dismissed ${where} without an answer.` : 'Dismissed without an answer.';
  }
  if (p.state === 'withdrawn') return 'Withdrawn by the agent that asked.';
  if (p.resolved?.reason === 'poster-gone') return 'Its terminal ended, so nobody is left to hear an answer.';
  return null;
}

/**
 * Why words typed for a post were not sent, once the post takes no answer: the card shows them with the words, so
 * what the user wrote is never lost to a terminal that ended meanwhile. Null while it can be answered or its answer waits for its host, and once it
 * was answered, dismissed or withdrawn.
 */
export function unsentWord(p: Post): string | null {
  if (p.answerable || p.answerWaits || p.answer || p.state !== 'open') return null;
  return p.resolved && p.resolved.reason !== 'poster-gone'
    ? 'Not sent: this no longer takes a reply.'
    : 'Not sent: its terminal ended, so nobody is left to hear a reply.';
}

/**
 * A post's question as an interview question, so it is drawn by the interview's option cards
 * (`ChoiceKind`: recommendation, previews side by side, number keys) — the one renderer for a choice the
 * user makes. Free text stays the post's own reply box, so "something else" is not offered twice.
 */
export function interviewQuestionOf(p: Post, title: string): InterviewQuestion | null {
  const q = p.question;
  if (!q || q.options.length === 0) return null;
  const known = q.recommended.filter((id) => q.options.some((o) => o.id === id));
  return {
    id: p.id,
    title,
    kind: q.multiple ? 'multi' : 'choice',
    options: q.options.map((o) => ({
      id: o.id,
      label: o.label,
      ...(o.detail ? { detail: o.detail } : {}),
      ...(o.preview ? { preview: o.preview } : {}),
      ...(o.previewMarkdown ? { previewMarkdown: o.previewMarkdown } : {})
    })),
    buckets: [],
    states: [],
    arrows: [],
    recommended: q.multiple ? known : known[0],
    allowOther: false
  };
}

/** The interview draft that shows `choices` picked. */
export function draftOfChoices(choices: readonly string[], multiple: boolean): Draft {
  return multiple ? { choices: [...choices] } : choices[0] ? { choice: choices[0] } : {};
}

/** The choices an interview draft holds. */
export function choicesOfDraft(d: Draft, multiple: boolean): string[] {
  if (multiple) return [...(d.choices ?? [])];
  return d.choice && d.choice !== 'other' ? [d.choice] : [];
}

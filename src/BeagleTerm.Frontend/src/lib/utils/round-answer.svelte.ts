/**
 * The user's work on a Program Question round, for whichever card shows it (the window's `RoundCard`, the phone's
 * `MobileRound`): the drafts and where they are kept, what a change of the round does to them, and when the answer may
 * go. Call it while the card's component is being made; it lives as long as the card.
 */
import type { Post } from '$lib/stores/post-model';
import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
import { fileQuestionOf } from './question-files';
import { draftKeyOf, roundDrafts } from '$lib/stores/post-drafts';
import {
  ARMING_MS, canSubmit, carryDrafts, collectRoundAnswers, initialDrafts, roundFingerprint, type PostRound, type QuestionDraft
} from './post-round';

export type RoundAnswers = ReturnType<typeof collectRoundAnswers>;

const NOTHING: QuestionDraft = { choices: [], text: '' };

/**
 * `send` resolves to a refusal in words, or null when the answer was taken. `files`: those on the round, which `send` puts with the
 * answer; they are words of the one question that takes them.
 */
export function createRoundAnswer(of: () => Post, send: (post: Post, answers: RoundAnswers) => Promise<string | null>, files: () => ChatAttachments | null = () => null) {
  const post = $derived(of());
  const round = $derived(post.round as PostRound);

  let drafts = $state<Record<string, QuestionDraft>>({});
  let draftsFor: PostRound | null = null;
  let fingerprint = '';
  let changed = $state(false);
  let armedAt = $state(0);
  let now = $state(Date.now());
  let sending = $state(false);

  $effect(() => {
    const fp = roundFingerprint(post, round);
    if (draftsFor?.id === round.id && fp === fingerprint) return;
    // A card opened again goes on from what was written on it, with Send disarmed as on any that appears.
    const kept = draftsFor?.id === round.id ? undefined : roundDrafts.get(draftKeyOf(post));
    if (kept?.round.id === round.id) {
      drafts = kept.drafts;
      draftsFor = kept.round;
      if (kept.fingerprint === fp) {
        changed = false;
        draftsFor = round;
        fingerprint = fp;
        armedAt = Date.now() + ARMING_MS;
        return;
      }
    }
    const sameRound = draftsFor?.id === round.id;
    drafts = sameRound ? carryDrafts(drafts, draftsFor, round) : initialDrafts(round);
    changed = sameRound;
    draftsFor = round;
    fingerprint = fp;
    // What the change took away stays away when the card is opened again.
    if (roundDrafts.get(draftKeyOf(post))) keep();
    armedAt = Date.now() + ARMING_MS;
  });

  // Apart from the effect above, which runs on every update of the post: one that changes nothing in the round (its
  // agent ended) must not take this timer with it, or Send stays disarmed for good.
  $effect(() => {
    const t = setTimeout(() => { now = Date.now(); }, Math.max(0, armedAt - Date.now()) + 20);
    return () => clearTimeout(t);
  });

  const armed = $derived(now >= armedAt);
  /** The drafts as the answer will have them: a file alone answers its question. */
  const withFiles = $derived.by(() => {
    const on = files()?.items.length ? fileQuestionOf(post) : null;
    return on === null || drafts[on]?.text.trim() ? drafts : { ...drafts, [on]: { ...(drafts[on] ?? NOTHING), text: 'file' } };
  });

  function keep() {
    roundDrafts.keep(draftKeyOf(post), { drafts: $state.snapshot(drafts) as Record<string, QuestionDraft>, round, fingerprint });
  }

  /** What the user wrote on one question that is not in the answer the round got (another device may have been first); null when nothing. */
  function unsentWords(questionId: string): string | null {
    if (round.questions.find((q) => q.id === questionId)?.kind === 'beagleterm.scale') return null;
    const words = drafts[questionId]?.text.trim();
    return words && words !== answerTo(post, questionId)?.text ? words : null;
  }

  return {
    get round(): PostRound {
      return round;
    },
    /** The program changed the question while the card was open. */
    get changed(): boolean {
      return changed;
    },
    /** False for a moment whenever the round appears or changes, so a press meant for something else cannot answer it. */
    get armed(): boolean {
      return armed;
    },
    get now(): number {
      return now;
    },
    get sending(): boolean {
      return sending;
    },
    get canSend(): boolean {
      return armed && !sending && !files()?.blocked && canSubmit(round, withFiles);
    },
    /** Something is written that was not sent: a closed card keeps showing it. */
    get unsent(): boolean {
      return round.questions.some((q) => unsentWords(q.id) !== null);
    },
    unsentWords,
    draft(questionId: string): QuestionDraft {
      return drafts[questionId] ?? NOTHING;
    },
    set(questionId: string, draft: QuestionDraft): void {
      drafts = { ...drafts, [questionId]: draft };
      keep();
      now = Date.now();
    },
    /** Sends what the user chose. Resolves to a refusal in words, or null (also when it may not go yet). */
    async submit(): Promise<string | null> {
      if (!armed || sending) return null;
      sending = true;
      // Taken now: the card can be on another round by the time the answers are in.
      const answered = draftKeyOf(post);
      const refused = await send(post, collectRoundAnswers(round, drafts));
      sending = false;
      // Taken from here or from somewhere else: only words that are in the answer are done with.
      if (!refused && post.answer && !round.questions.some((q) => unsentWords(q.id) !== null)) roundDrafts.forget(answered);
      return refused;
    }
  };
}

export type RoundAnswer = ReturnType<typeof createRoundAnswer>;

function answerTo(post: Post, questionId: string): { choices?: string[]; text?: string | null } | undefined {
  return (post.answer?.values as Record<string, { choices?: string[]; text?: string | null }> | null | undefined)?.[questionId];
}

/** What the user answered to one question of a closed round, in labels; null when they skipped it. */
export function answeredWords(post: Post, questionId: string): string | null {
  const q = post.round?.questions.find((x) => x.id === questionId);
  const got = answerTo(post, questionId);
  if (!q || !got) return null;
  const labels = (got.choices ?? []).map((c) => q.options.find((o) => o.id === c)?.label ?? c);
  return [labels.join(', '), got.text ?? ''].filter(Boolean).join(' — ');
}

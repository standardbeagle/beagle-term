/**
 * The interview popup: which interview (bctl's `beagle-interview/1` frame surface) the window is
 * showing in its modal dialog, if any. An interview is never drawn inside a pane any more — it had a
 * fixed-height block across the top of the agent's terminal, its own scrollbar, and questions cut
 * off under the terminal. The pane, the chat, the dock card and the Inbox carry a button instead
 * (`InterviewChip`), and every one of them opens the one popup through here.
 *
 * Closing the popup is "not now": nothing is sent and the interview stays waiting, with its drafts
 * in `interviewState`. Ending or dismissing an interview stays an explicit act inside it.
 *
 * Held by the surface's owner and id (the same pair the To review list uses), so the popup follows
 * the surface across reconnects and re-lists; it closes itself when the surface is gone.
 */
import { surfaceKey, type Surface } from './surfaces.svelte';
import { INTERVIEW_APP, progress, readInterview, type InterviewStatus } from '$lib/components/surfaces/interview/interview-model';
import { interviewState, type InterviewSession } from '$lib/components/surfaces/interview/interview-state.svelte';

/** An interview, whichever renderer draws it (native, or its page when this build cannot). */
export function isInterview(s: Pick<Surface, 'kind' | 'data'>): boolean {
  return s.kind === 'frame' && s.data.app === INTERVIEW_APP;
}

export type InterviewChipTone = 'needs' | 'waiting' | 'quiet';

export interface InterviewChipView {
  text: string;
  tone: InterviewChipTone;
  status: InterviewStatus | 'ended';
}

/**
 * What an interview's button says. `session` is this window's draft state for it (absent until the
 * questions were first shown): it knows what has been answered and whether this round was sent.
 * Needs-you only while the agent waits on the user.
 */
export function interviewChip(s: Pick<Surface, 'data' | 'state'>, session: InterviewSession | undefined): InterviewChipView {
  if (s.state === 'closed') return { text: 'Questions · ended', tone: 'quiet', status: 'ended' };
  const data = readInterview(s.data);
  const sent = !!session && session.sentRound === data.round && session.round === data.round;
  switch (data.status) {
    case 'asking': {
      if (sent) return { text: 'Sent — waiting for the agent', tone: 'waiting', status: 'asking' };
      // Only the required ones are left to do.
      const { answered, total } = progress(data.questions, session && session.round === data.round ? session.drafts : {});
      const left = session && session.round === data.round ? total - answered : total;
      const round = data.round ? ` · round ${data.round}` : '';
      return { text: `Questions${round} · ${left ? `${left} to answer` : 'ready to send'}`, tone: 'needs', status: 'asking' };
    }
    case 'summary':
      return sent
        ? { text: 'Sent — waiting for the agent', tone: 'waiting', status: 'summary' }
        : { text: 'Questions · summary to confirm', tone: 'needs', status: 'summary' };
    case 'thinking':
      return { text: 'Questions · the agent is working', tone: 'waiting', status: 'thinking' };
    case 'done':
      return { text: 'Questions · finished', tone: 'quiet', status: 'done' };
    default:
      return { text: 'Questions', tone: 'quiet', status: '' };
  }
}

/** An interview's button as it stands in this window. */
const chipOf = (s: Surface): InterviewChipView =>
  interviewChip(s, interviewState.get(surfaceKey(s.sessionManagerId, s.ownerProcessId, s.id)));

/** Whether an interview still has something to say on its terminal: it asks, or its agent is working on the answer. */
export function interviewIsLive(s: Surface): boolean {
  return isInterview(s) && chipOf(s).tone !== 'quiet';
}

/**
 * Whether a surface waits for the user's answer NOW — the one rule behind every count, mark and alarm. Being an
 * interview is not it: a finished or answered one is kept as the record, and used to be counted (and to make a dock icon
 * throb) for good.
 */
export function surfaceWaits(s: Surface): boolean {
  if (s.state === 'closed' || s.review?.state === 'submitted') return false;
  return isInterview(s) ? chipOf(s).tone === 'needs' : s.review?.state === 'pending';
}

export interface InterviewTarget {
  ownerProcessId: string;
  id: string;
}

function createInterviewPopup() {
  let target = $state<InterviewTarget | null>(null);
  /** What had focus when it opened, for the popup to hand back. Plain: an element, never rendered. */
  let opener: HTMLElement | null = null;

  return {
    get target(): InterviewTarget | null {
      return target;
    },
    /** Whether `s` is the interview the popup shows. */
    showing(s: Pick<Surface, 'ownerProcessId' | 'id'>): boolean {
      return !!target && target.ownerProcessId === s.ownerProcessId && target.id === s.id;
    },
    /**
     * Opens the popup on one interview. `from` is the control the user pressed (focus returns to it,
     * or its rebuilt twin, on close); without one, whatever has focus now.
     */
    open(s: InterviewTarget, from?: HTMLElement | null): void {
      const active = typeof document !== 'undefined' && document.activeElement instanceof HTMLElement ? document.activeElement : null;
      opener = from ?? active;
      target = { ownerProcessId: s.ownerProcessId, id: s.id };
    },
    /** Takes the opener (once): the popup reads it as it mounts. */
    takeOpener(): HTMLElement | null {
      const el = opener;
      opener = null;
      return el;
    },
    /** "Not now": the popup goes, the interview stays exactly as it was. */
    close(): void {
      target = null;
    },
    /** Test seam. */
    reset(): void {
      target = null;
      opener = null;
    }
  };
}

export const interviewPopup = createInterviewPopup();

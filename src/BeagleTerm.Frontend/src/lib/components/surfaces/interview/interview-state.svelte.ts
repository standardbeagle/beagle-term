/**
 * What the user has typed into each interview, kept outside the component: a desktop switch
 * destroys the surface's component (`.claude/rules/no-dom-state.md`), and a half-answered round must
 * come back as it was left. Keyed by the surface (`surfaceKey`); a new round starts clean, the same
 * round's data again (beaglectl's "thinking" repaint, a re-list after a reconnect) keeps everything.
 *
 * Nothing here is the conversation itself — that is the surface's data on the daemon. This is the
 * draft of one answer, which nobody else needs.
 */
import { KIND_LOGIC, newTiming, type Draft, type InterviewData, type Timing } from './interview-model';

export interface InterviewSession {
  round: number;
  drafts: Record<string, Draft>;
  timing: Timing;
  /** The round whose answer this window sent, until the agent answers with a new round. */
  sentRound: number;
  summary: Record<string, string>;
  summaryNote: string;
}

/** A window open for days meets many interviews; it remembers the drafts of the most recent few. */
export const MAX_SESSIONS = 32;

function createInterviewState() {
  let sessions = $state<Record<string, InterviewSession>>({});
  let recent: string[] = [];

  return {
    /**
     * Makes `key`'s session match `data`'s round, creating a draft for every question. A state
     * write: call it from component init, an effect or an event, never from a template or $derived.
     */
    prepare(key: string, data: InterviewData, now = Date.now()): void {
      if (!sessions[key]) {
        sessions[key] = { round: -1, drafts: {}, timing: newTiming(now), sentRound: 0, summary: {}, summaryNote: '' };
        recent = [...recent.filter((k) => k !== key), key];
        while (recent.length > MAX_SESSIONS) delete sessions[recent.shift()!];
      }
      const s = sessions[key];
      if (s.round !== data.round) {
        s.round = data.round;
        s.drafts = {};
        s.timing = newTiming(now);
        s.summary = {};
        s.summaryNote = '';
      }
      for (const q of data.questions) {
        if (!s.drafts[q.id]) s.drafts[q.id] = KIND_LOGIC[q.kind]?.init(q) ?? {};
      }
    },
    get(key: string): InterviewSession | undefined {
      return sessions[key];
    },
    forget(key: string): void {
      delete sessions[key];
      recent = recent.filter((k) => k !== key);
    },
    /** Test seam. */
    reset(): void {
      sessions = {};
      recent = [];
    }
  };
}

export const interviewState = createInterviewState();

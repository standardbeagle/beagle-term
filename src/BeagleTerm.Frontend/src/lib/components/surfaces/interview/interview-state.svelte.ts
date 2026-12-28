/**
 * What the user has typed into each interview, kept outside the component: a desktop switch
 * destroys the surface's component (`.claude/rules/no-dom-state.md`), and a half-answered round must
 * come back as it was left. Keyed by the surface (`surfaceKey`); a new round starts clean, the same
 * round's data again (bctl's "thinking" repaint, a re-list after a reconnect) keeps everything.
 *
 * Nothing here is the conversation itself — that is the surface's data on the daemon. This is the
 * draft of one answer, which nobody else needs.
 */
import { KIND_LOGIC, newTiming, type Draft, type InterviewData, type Timing } from './interview-model';

export interface InterviewSession {
  round: number;
  drafts: Record<string, Draft>;
  timing: Timing;
  /**
   * The round whose answer this window sent, until the agent answers. Cleared whenever the agent
   * shows different questions, not only a different round number: an interview the user closed and
   * the agent then started again under the same surface id begins at round 1 once more, and keeping
   * "round 1 was sent" locked the new questions behind "Sent. Waiting for the agent".
   */
  sentRound: number;
  /** Which interview's round this is: the title and question ids. A change starts the round clean. */
  roundIdentity: string;
  /** What the questions say. A change means the agent answered, so nothing is still awaited. */
  content: string;
  summary: Record<string, string>;
  summaryNote: string;
  /** The round's last field: what the user has to say beyond its questions. */
  roundNote: string;
  /**
   * An answer of this interview is on its way, its drawing or recording first when `uploading`. Kept here and not by the
   * component: the panel moves on meanwhile, and the interview opened again must still wait for it.
   */
  sending: boolean;
  uploading: boolean;
  /** What was refused, and the questions that were up when it was said (`about`): it goes with them. */
  refused: { about: string; text: string } | null;
  /** The questions up now, as `aboutOf` names them. */
  about: string;
}

/** A window open for days meets many interviews; it remembers the drafts of the most recent few. */
export const MAX_SESSIONS = 32;

function roundIdentityOf(data: InterviewData): string {
  return JSON.stringify([data.title, data.questions.map((q) => q.id)]);
}

function contentOf(data: InterviewData): string {
  return JSON.stringify([data.intro ?? null, data.questions.map((q) => [q.id, q.title])]);
}

/** The questions that are up, as far as a refusal is about them. */
export function aboutOf(key: string, data: InterviewData): string {
  return JSON.stringify([key, data.status, data.round, data.title, data.questions.map((q) => [q.id, q.title])]);
}

/**
 * One answer on its way, taken at the press: what comes back is about the interview and round it was sent from,
 * whatever the panel shows by then. The model of it: tests/Statewalk/models/window/interview-send.kdl.
 */
export interface SendTicket {
  /** The interview that sent it. */
  readonly session: InterviewSession;
  /**
   * Kept on that interview. One that comes after the agent moved on says what it was about, no more: it may be about
   * any of the buttons, and when the host stayed silent nobody knows whether the answer arrived.
   */
  refused(text: string): void;
  /** Marks the round sent, and only while the interview still is what was answered. */
  accepted(): void;
  /** However it went: it is no longer on its way. */
  over(): void;
}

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
        sessions[key] = {
          round: -1, drafts: {}, timing: newTiming(now), sentRound: 0, summary: {}, summaryNote: '', roundNote: '',
          roundIdentity: '', content: '', sending: false, uploading: false, refused: null, about: ''
        };
        recent = [...recent.filter((k) => k !== key), key];
        while (recent.length > MAX_SESSIONS) delete sessions[recent.shift()!];
      }
      const s = sessions[key];
      const identity = roundIdentityOf(data);
      const content = contentOf(data);
      s.about = aboutOf(key, data);
      if (s.round !== data.round || s.roundIdentity !== identity) {
        s.round = data.round;
        s.roundIdentity = identity;
        s.drafts = {};
        s.timing = newTiming(now);
        s.summary = {};
        s.summaryNote = '';
        s.roundNote = '';
        s.sentRound = 0;
      }
      if (s.content !== content) {
        // A first prepare records the content; only a later change is the agent answering.
        if (s.content !== '') s.sentRound = 0;
        s.content = content;
      }
      for (const q of data.questions) {
        if (!s.drafts[q.id]) s.drafts[q.id] = KIND_LOGIC[q.kind]?.init(q) ?? {};
      }
    },
    get(key: string): InterviewSession | undefined {
      return sessions[key];
    },
    /** Null while an answer of this interview is already on its way, or there is no session. */
    beginSend(key: string): SendTicket | null {
      const sent = sessions[key];
      if (!sent || sent.sending) return null;
      const { round, roundIdentity, content, about } = sent;
      sent.sending = true;
      sent.refused = null;
      return {
        session: sent,
        refused(text) {
          sent.refused = { about: sent.about, text: about === sent.about ? text : `About the step before this one: ${text}` };
        },
        accepted() {
          if (sessions[key] === sent && sent.round === round && sent.roundIdentity === roundIdentity && sent.content === content)
            sent.sentRound = round;
        },
        over() {
          sent.sending = false;
          sent.uploading = false;
        }
      };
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

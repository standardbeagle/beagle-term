/**
 * Which question of the program a terminal's automatic reply answers.
 *
 * A program asks its terminal things (where is the cursor, what is the background colour), and xterm answers by itself.
 * Every window that shows the terminal answers, and none knows of the others: the program read one reply, and the others
 * stood in front of the next command as typed text (`4;18R4;18R`). Two replies to one question are sent with the same name:
 * the output frame the question ended in, which every window gets alike (`seq`), the reply's text, and which one of that text to
 * that frame it is. The session server passes one reply per name on (AnsweredQuestions.cs).
 *
 * The text is in the name so that only the same reply is ever held back. A window that opened between the two halves of a
 * question never answers that one, and its first reply is to the next. Two windows that differ (in size, in colours) both get
 * theirs through, as before: one reply too many, where a wrong guess would lose a program the only one.
 *
 * What the user does is never named, and a key is never taken for a reply: a report of the first row and Shift+F3 are the
 * same bytes.
 */

export interface AnswerName {
  seq: number;
  text: string;
  index: number;
}

/** A focus report comes from the window, not from output, and xterm does not mark it as the user's. */
const FOCUS_REPORT = /^\x1b\[[IO]$/;

/** A longer reply is not named (the session server would refuse the name: AnswerName.MaxTextLength). */
const MAX_TEXT = 64;

/** A clipboard is read in its own time: the frame being parsed when its contents come is not the one that asked. */
const CLIPBOARD = /^\x1b\]52;/;

export class QuestionAnswers {
  /** The frames handed to xterm and not parsed yet, oldest first: the first one is the one that asks. */
  private frames: Array<number | undefined> = [];
  private readonly replies = new Map<string, number>();
  private byUser = false;

  /** A frame is on its way into xterm. Undefined: it has no number (a repaint, an older session server). */
  written(seq: number | undefined): void {
    this.frames.push(seq);
  }

  /** xterm has parsed the oldest frame. */
  parsed(): void {
    this.frames.shift();
    this.replies.clear();
  }

  /** xterm says that the data it is about to send is the user's. */
  userInput(): void {
    this.byUser = true;
  }

  /** The question that `data`, just sent by xterm, answers; undefined when it answers none, or none that can be named. */
  nameOf(data: string): AnswerName | undefined {
    const byUser = this.byUser;
    this.byUser = false;
    if (byUser || this.frames.length === 0 || data.length > MAX_TEXT || FOCUS_REPORT.test(data) || CLIPBOARD.test(data)) return undefined;
    const seq = this.frames[0];
    if (seq === undefined) return undefined;
    const index = this.replies.get(data) ?? 0;
    this.replies.set(data, index + 1);
    return { seq, text: data, index };
  }
}

/** The part of xterm that tells the user's input from its own replies. Not in its public API. */
interface CoreWithInput {
  _core?: { coreService?: { onUserInput?: (listener: () => void) => { dispose(): void } } };
}

/** Undefined when xterm no longer says whose input it is: nothing may be named then, or a key could be dropped as a reply. */
export function questionAnswersOf(terminal: unknown): QuestionAnswers | undefined {
  const core = (terminal as CoreWithInput)._core?.coreService;
  if (typeof core?.onUserInput !== 'function') return undefined;
  const answers = new QuestionAnswers();
  core.onUserInput(() => answers.userInput());
  return answers;
}

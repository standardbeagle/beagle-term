/**
 * Which question of the program a terminal's automatic reply answers.
 *
 * A program asks its terminal things (where is the cursor, what is the background colour), and xterm answers by itself.
 * Every window that shows the terminal answers, and none knows of the others: the program read one reply, and the others
 * stood in front of the next command as typed text (`4;18R4;18R`). Two replies to one question are sent with the same name:
 * the output frame the question ended in, which every window gets alike (`seq`), what was asked, and which one of those in
 * that frame it is. The session server passes one reply per name on (AnsweredQuestions.cs).
 *
 * What was asked is the reply's text, so that only the same reply is ever held back, except where windows answer the same
 * question differently: the cursor is on another row in a narrower window (`7;1R` beside `5;1R`), and a colour is the theme's.
 * There it is the reply without what differs (`asks`). A window that opened between the two halves of such a question can take
 * the first one's name for the second; the program still reads as many replies as it asked questions.
 *
 * The terminal's size goes along: a window that shows the terminal in another size than the program has does not know where the
 * program's cursor is, and the session server says it instead (TerminalQuestions.cs).
 *
 * What the user does is never named, and a key is never taken for a reply: a report of the first row and Shift+F3 are the
 * same bytes.
 */

export interface AnswerName {
  seq: number;
  text: string;
  index: number;
  /** What was asked, when the text does not say it alike in every window. */
  asks?: string;
  cols?: number;
  rows?: number;
}

/** Replies that differ between windows; what stays without the differing part is what was asked. */
const DIFFERS: ReadonlyArray<[RegExp, string]> = [
  [/^(\x1b\[\??)\d+;\d+R$/, '$1R'], // where the cursor is
  [/^(\x1b\[[468];)\d+;\d+t$/, '$1t'], // how large the window, a cell or the text is
  [/^(\x1b\](?:4;\d+|1\d);)rgb:.*$/s, '$1rgb'], // a colour
  [/^(\x1b\[\?997;)\d+n$/, '$1n'], // light or dark
];

function askedBy(reply: string): string | undefined {
  for (const [form, asks] of DIFFERS) if (form.test(reply)) return reply.replace(form, asks);
  return undefined;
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

  /** `size`: the terminal's, as it is when it replies. */
  constructor(private readonly size?: () => { cols: number; rows: number }) {}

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
    const asks = askedBy(data);
    const index = this.replies.get(asks ?? data) ?? 0;
    this.replies.set(asks ?? data, index + 1);
    return asks === undefined ? { seq, text: data, index } : { seq, text: data, index, asks, ...this.size?.() };
  }
}

/** The part of xterm that tells the user's input from its own replies. Not in its public API. */
interface CoreWithInput {
  cols?: number;
  rows?: number;
  _core?: { coreService?: { onUserInput?: (listener: () => void) => { dispose(): void } } };
}

/** Undefined when xterm no longer says whose input it is: nothing may be named then, or a key could be dropped as a reply. */
export function questionAnswersOf(terminal: unknown): QuestionAnswers | undefined {
  const xterm = terminal as CoreWithInput;
  const core = xterm._core?.coreService;
  if (typeof core?.onUserInput !== 'function') return undefined;
  const answers = new QuestionAnswers(() => ({ cols: xterm.cols ?? 0, rows: xterm.rows ?? 0 }));
  core.onUserInput(() => answers.userInput());
  return answers;
}

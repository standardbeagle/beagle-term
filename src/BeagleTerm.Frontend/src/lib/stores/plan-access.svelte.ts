/**
 * What of the backlog can be done from here. The BeagleTerm window may do everything; a paired device may plan, start and
 * move work when its host says so (`mayMovePlan` of its session, the host's device gate), and never pauses, retries or
 * removes any. Whether it may answer what an agent asks is told the same way (`mayAnswerPrompt`). The pages only ask this,
 * and never what they run on.
 */
let mayMove = $state(true);
let device = $state(false);
let told = $state(false);
/** Whether it may send files to a host: a switch of its own among a device's. */
let mayAttach = $state(true);
/** Null: its host has not said. */
let mayAnswer = $state<boolean | null>(true);

/** Why the order cannot be changed from here, and where that is given. The name is the one the device's settings show. */
export const MAY_NOT_MOVE = "This device may not start agents, so it can't change the order. Turn on “Start agents” for it in Settings › Remote access on your computer.";

/** The same for a page as a whole, in place of the controls that are missing on it. */
export const MAY_NOT_WORK = "This device may not start agents, so it can't add, start or move work. Turn on “Start agents” for it in Settings › Remote access on your computer.";

/** In place of the buttons that change goals: only the window changes them, whatever a device may do else. */
export const MAY_NOT_GOALS = 'Goals are set and changed in the BeagleTerm window on your computer.';

/** In place of either while the computer has not answered. */
export const NOT_ASKED = "Your computer hasn't said yet whether this device may start agents, so the order can't be changed.";

/** In place of a question's buttons. Answering comes with the pairing and has no switch of its own. */
export const MAY_NOT_ANSWER = 'This device may not answer. To change that, remove it and pair it again in Settings › Remote access on your computer.';
const NOT_ASKED_ANSWER = "Your computer hasn't said yet whether this device may answer.";

export const planAccess = {
  get mayMove() { return mayMove; },
  get mayAttach() { return mayAttach; },
  /** Pause, retry, remove, clear, import: only in the window. */
  get mayManage() { return !device; },
  /** Its host has said that this device may not. Until it has said anything, nothing can be done and no setting is to blame. */
  get isRefused() { return device && told && !mayMove; },
  /** Why what an agent asks can't be answered from here; null when it can. */
  get mayNotAnswer(): string | null { return mayAnswer ? null : mayAnswer === null ? NOT_ASKED_ANSWER : MAY_NOT_ANSWER; },
  /** This is a paired device, and its host has not said what it may do. */
  unasked() { [device, told, mayMove, mayAnswer, mayAttach] = [true, false, false, null, false]; },
  /** What its host said of it. An ask that fails changes nothing: the last answer stands, and the host's gate decides anyway. */
  ofDevice(may: boolean, answer: boolean | null = null, attach = false) { [device, told, mayMove, mayAnswer, mayAttach] = [true, true, may, answer, attach]; },
  /** Test seam: the window again. */
  reset() { [device, told, mayMove, mayAnswer, mayAttach] = [false, false, true, true, true]; },
  /** The device gate refused a move: the permission was taken away while the page was open. */
  refused() { [told, mayMove] = [true, false]; },
  /** The same for an answer. */
  answerRefused() { mayAnswer = false; }
};

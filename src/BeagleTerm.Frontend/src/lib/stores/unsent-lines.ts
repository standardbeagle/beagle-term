/**
 * Lines the user has submitted that no host has been asked to run yet. Between Enter and `sm:exec` a CLI's line is
 * accepted and claimed with the desktop's daemon, and waits for a machine still connecting: there is no execution to
 * cancel in that time, so Ctrl+C withdraws the line here and it is never sent
 * (tests/Statewalk/models/checked/ctrl-c-before-sent.kdl).
 */
export interface UnsentLine {
  /** Ctrl+C took it back: whoever holds it sends nothing. Read after every await. */
  readonly withdrawn: boolean;
  /** It was sent, or will not be: Ctrl+C has nothing to withdraw any more. */
  close(): void;
}

interface Entry extends UnsentLine {
  withdrawn: boolean;
  processId: string;
  onWithdrawn: () => void;
}

const open: Entry[] = [];

export const unsentLines = {
  /** `onWithdrawn` runs once, inside the key press. */
  open(processId: string, onWithdrawn: () => void): UnsentLine {
    const entry: Entry = { withdrawn: false, processId, onWithdrawn, close: () => remove(entry) };
    open.push(entry);
    return entry;
  },

  /** Withdraws the newest line of `processId` that was not sent. False when there is none. */
  withdrawNewest(processId: string): boolean {
    const entry = open.findLast((e) => e.processId === processId);
    if (!entry) return false;
    remove(entry);
    entry.withdrawn = true;
    entry.onWithdrawn();
    return true;
  },

  /** Test seam. */
  _reset(): void {
    open.length = 0;
  }
};

function remove(entry: Entry): void {
  const i = open.indexOf(entry);
  if (i >= 0) open.splice(i, 1);
}

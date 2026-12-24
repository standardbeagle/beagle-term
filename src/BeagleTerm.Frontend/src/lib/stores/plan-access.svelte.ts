/**
 * What of the backlog can be done from here. The BeagleTerm window may do everything; a paired device may plan, start and
 * move work when its host says so (`mayMovePlan` of its session, the host's device gate), and never pauses, retries or
 * removes any. The pages only ask this, and never what they run on.
 */
let mayMove = $state(true);
let device = $state(false);

/** Why the order cannot be changed from here, and where that is given. The name is the one the device's settings show. */
export const MAY_NOT_MOVE = "This device may not start agents, so it can't change the order. Turn on “Start agents” for it in Settings › Remote access on your computer.";

/** The same for a page as a whole, in place of the controls that are missing on it. */
export const MAY_NOT_WORK = "This device may not start agents, so it can't add, start or move work. Turn on “Start agents” for it in Settings › Remote access on your computer.";

export const planAccess = {
  get mayMove() { return mayMove; },
  /** Pause, retry, remove, clear, import: only in the window. */
  get mayManage() { return !device; },
  /** This is a paired device, and what its host said of it; `false` until it has said something. */
  ofDevice(may: boolean) { device = true; mayMove = may; },
  /** Test seam: the window again. */
  reset() { device = false; mayMove = true; },
  /** The device gate refused a move: the permission was taken away while the page was open. */
  refused() { mayMove = false; }
};

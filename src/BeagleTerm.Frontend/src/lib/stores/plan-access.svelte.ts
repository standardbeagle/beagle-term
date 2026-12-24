/**
 * Whether a move of the backlog can be made from here. The BeagleTerm window may; a paired device may when its host says so
 * (`mayMovePlan` of its session, the host's device gate). The page only asks this, and never what it runs on.
 */
let mayMove = $state(true);

/** Why the order cannot be changed from here, and where that is given. The name is the one the device's settings show. */
export const MAY_NOT_MOVE = "This device may not start agents, so it can't change the order. Turn on “Start agents” for it in Settings › Remote access on your computer.";

export const planAccess = {
  get mayMove() { return mayMove; },
  /** This is a paired device, and what its host said of it; `false` until it has said something. */
  ofDevice(may: boolean) { mayMove = may; },
  /** The device gate refused a move: the permission was taken away while the page was open. */
  refused() { mayMove = false; }
};

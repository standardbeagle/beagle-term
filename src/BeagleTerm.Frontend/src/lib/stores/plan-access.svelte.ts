/**
 * Whether a move of the backlog can be made from here. The BeagleTerm window may; a paired device may when its host says so
 * (`mayMovePlan` of its session, the host's device gate). The page only asks this, and never what it runs on.
 */
let mayMove = $state(true);

export const planAccess = {
  get mayMove() { return mayMove; },
  /** This is a paired device, and what its host said of it; `false` until it has said something. */
  ofDevice(may: boolean) { mayMove = may; }
};

/**
 * Whether the press the web view just reported (`navigator.userActivation`) was the user's in one frame of the window.
 *
 * The web view tells the window that there was a press in a frame, never in which one, and a page can take the focus by
 * script. So the window goes by what it sees itself. All times are `performance.now()`; -Infinity is never.
 */
export interface FrameTimes {
  /** The mouse last came over the frame, and is still there; null when it is not. */
  mouseCameAt: number | null;
  /** The last key or press in the window's own document. */
  ownPressAt: number;
  /** The last moment another frame was seen with the focus: what is typed there the window does not see. */
  otherFrameAt: number;
}

/** How long the web view counts a press as just made. */
export const PRESS_LASTS_MS = 5000;

export function pressedInFrame(now: number, { mouseCameAt, ownPressAt, otherFrameAt }: FrameTimes): boolean {
  const recent = (at: number) => now - at <= PRESS_LASTS_MS;
  // Nobody pressed anywhere else that recently.
  if (!recent(ownPressAt) && !recent(otherFrameAt)) return true;
  // Or the mouse has come here since: a mouse that only rests here while the user types elsewhere says nothing.
  return mouseCameAt !== null && mouseCameAt > ownPressAt && (!recent(otherFrameAt) || recent(mouseCameAt));
}

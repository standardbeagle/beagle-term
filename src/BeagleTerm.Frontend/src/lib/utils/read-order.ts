/**
 * The order in which panel contents were asked for. The host answers reads as each finishes, so the answer that arrives
 * last is not always the newest; a panel shows an answer only while nothing asked for later is on screen.
 */
export interface PanelRead {
  /** {@link nextRead}, taken when the question went out (for a change's own reply: when it arrived). */
  asked: number;
  /** A refresh nobody pressed: it repeats the scope on screen, so it never undoes a scope being fetched. */
  automatic?: boolean;
}

/** What a widget hands its panel. Without `read` it is an edit of what is on screen, not an answer. */
export type OnPanelData = (data: Record<string, unknown>, read?: PanelRead) => void;

let last = 0;

export function nextRead(): number {
  return ++last;
}

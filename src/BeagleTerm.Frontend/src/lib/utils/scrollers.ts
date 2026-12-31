/** What scrolls up and down by itself around `from`, inside `within`: the nearest first. A long output in a chat does, and an approval's command. */
export function scrollersAround(from: Element | null, within: Element): HTMLElement[] {
  const found: HTMLElement[] = [];
  for (let el = from; el && el !== within; el = el.parentElement) {
    if (!(el instanceof HTMLElement) || el.scrollHeight <= el.clientHeight) continue;
    const y = getComputedStyle(el).overflowY;
    if (y === 'auto' || y === 'scroll') found.push(el);
  }
  return found;
}

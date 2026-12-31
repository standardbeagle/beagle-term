/**
 * What a chat's agent asked and still waits for, the oldest first. An agent asks in parallel (its subagents work side by
 * side), so a second question can come while the first is on screen. The first stays until it is settled, then the next is
 * shown: the user answers what they read, and no question is dropped while its agent waits for ever.
 *
 * Model: `chat-asks`.
 */
export function createOpenAsks<T extends { requestId: string }>() {
  let open = $state<T[]>([]);
  return {
    /** The one on screen. */
    get shown(): T | null { return open[0] ?? null; },
    get ids(): string[] { return open.map((ask) => ask.requestId); },
    /** Behind those that wait; one that is open already is changed where it stands. */
    add(ask: T): void {
      open = open.some((o) => o.requestId === ask.requestId)
        ? open.map((o) => (o.requestId === ask.requestId ? ask : o)) : [...open, ask];
    },
    /** Answered, taken back, or closed without an answer. */
    settle(requestId: string): void { open = open.filter((o) => o.requestId !== requestId); },
    /** The turn that asked is over, or nobody is there to hear an answer. */
    clear(which: (ask: T) => boolean = () => true): void { open = open.filter((o) => !which(o)); }
  };
}

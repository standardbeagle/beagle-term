/** The window's copy of what waits for computers that are away (`given-list.svelte.ts`), over the window's wire. */
import { on } from './messages';
import { tryRequest } from './rpc';
import { createGivenList } from './given-list.svelte';
import { hostLinks } from './host-links.svelte';

export const given = createGivenList((method, payload) => tryRequest(method, payload));

/** Follows this computer's daemon. Returns the unsubscribers. Called by the posts store, which every window starts. */
export function followGiven(): Array<() => void> {
  return [
    on<Parameters<typeof given.apply>[0]>('delivery:givenChanged', given.apply),
    hostLinks.onLinked((l) => {
      if (l.connectionKey === 'local') void given.refresh();
    })
  ];
}

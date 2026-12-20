/** The window's copy of what waits for computers that are away (`given-list.svelte.ts`), over the window's wire. */
import { on, onConnectionChange } from './messages';
import { tryRequest } from './rpc';
import { createGivenList } from './given-list.svelte';

export const given = createGivenList((method, payload) => tryRequest(method, payload));

/** Follows this computer's daemon. Returns the unsubscribers. Called by the posts store, which every window starts. */
export function followGiven(): Array<() => void> {
  return [
    on<Parameters<typeof given.apply>[0]>('delivery:givenChanged', given.apply),
    // A session manager that connected may be on a daemon that started since: it does not know this window yet.
    on('sm:connected', () => void given.refresh()),
    onConnectionChange((change) => {
      if (change.status === 'connected') void given.refresh();
    })
  ];
}

/**
 * A details card held open by hover intent (`hover-intent.ts`) over one anchor element: the open
 * flag, the anchor's rect measured when it opens, an id for `aria-describedby`, and the activity
 * clock held while it is open so its durations tick. The dock card and the Sessions rail row share
 * it, so they open, close and travel onto the card the same way.
 *
 * Call it during component initialisation (it registers effects). Transient view state on purpose:
 * a hover does not survive a desktop switch.
 */
import { createHoverIntent, type HoverSource } from './hover-intent';
import { activityClock } from '$lib/stores/activity-clock.svelte';

export interface HoverCard {
  readonly open: boolean;
  readonly anchor: { top: number; left: number; right: number; bottom: number };
  readonly id: string;
  enter(source: HoverSource): void;
  leave(source: HoverSource): void;
  cancel(): void;
}

export function createHoverCard(anchorEl: () => HTMLElement | undefined, prefix = 'dock-hover'): HoverCard {
  let open = $state(false);
  let anchor = $state({ top: 0, left: 0, right: 0, bottom: 0 });
  const id = `${prefix}-${Math.random().toString(36).slice(2, 10)}`;
  const intent = createHoverIntent({
    onChange: (next) => {
      const el = anchorEl();
      if (next && el) {
        const r = el.getBoundingClientRect();
        anchor = { top: r.top, left: r.left, right: r.right, bottom: r.bottom };
      }
      open = next;
    }
  });
  $effect(() => () => intent.dispose());
  $effect(() => {
    if (!open) return;
    return activityClock.acquire();
  });
  return {
    get open() { return open; },
    get anchor() { return anchor; },
    id,
    enter: (s) => intent.enter(s),
    leave: (s) => intent.leave(s),
    cancel: () => intent.cancel()
  };
}

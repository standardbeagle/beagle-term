/**
 * One header per command (model `pane-tabs`): while a tile's pane has tabs, the tile's OWN header — its state,
 * its name, its ⋯ and its × — is the pane's CLI tab, in the tab row, rather than a second header under it. The
 * tab row offers a slot (`offer`), and the tile's block lends its header element to it (`moveInto`) and takes it
 * back when the slot goes. It is the same element throughout, so nothing about the header is drawn twice or
 * computed in a second place: its menu, its place card and its Close are the tile's own.
 *
 * Never DOM state (`no-dom-state`): what is recorded is which pane offers a slot; the element only moves.
 */
import { untrack } from 'svelte';

// Raw state, replaced on each change: the values are elements, never to be proxied. Writers read it untracked:
// they run inside effects (the offer, the action's update), which must not come to depend on what they write.
let slots = $state.raw<ReadonlyMap<string, HTMLElement>>(new Map());
let lentTo = $state.raw<ReadonlySet<HTMLElement>>(new Set());

function setSlot(host: string, el: HTMLElement | null) {
  const next = new Map(untrack(() => slots));
  if (el) next.set(host, el);
  else next.delete(host);
  slots = next;
}
function setLent(el: HTMLElement, on: boolean) {
  const now = untrack(() => lentTo);
  if (now.has(el) === on) return;
  const next = new Set(now);
  if (on) next.add(el);
  else next.delete(el);
  lentTo = next;
}

export const paneHeaderSlots = {
  /** A pane's tab row offers `host`'s header a place. Returns the withdrawal (only the offer it made). */
  offer(host: string, el: HTMLElement): () => void {
    setSlot(host, el);
    return () => {
      if (untrack(() => slots.get(host)) === el) setSlot(host, null);
    };
  },
  /** Where `host`'s header goes now, or null: it stays in its block. */
  slotOf(host: string | null | undefined): HTMLElement | null {
    return host ? slots.get(host) ?? null : null;
  },
  /** Whether a header is in this slot now (the tab row then draws no label or × of its own). */
  isLent(slot: HTMLElement | null | undefined): boolean {
    return !!slot && lentTo.has(slot);
  }
};

/** The headers asking for each slot, newest last: only the newest is in it (a resumed tile's new block). */
const askers = new Map<HTMLElement, Array<{ node: HTMLElement; show: (inSlot: boolean) => void }>>();

function settle(slot: HTMLElement) {
  const queue = askers.get(slot) ?? [];
  queue.forEach((a, i) => a.show(i === queue.length - 1));
  if (queue.length === 0) askers.delete(slot);
  setLent(slot, queue.length > 0);
}

/**
 * Svelte action: `node` lives in `target` while it is set, and in its own place (marked by a comment left there)
 * when it is not. A slot holds one header: when two blocks of one tile ask (a resumed tile keeps its ended block),
 * the newest is in it and the other stays home until it goes. Destroyed while lent, it leaves the slot with its
 * block — or with it, when the block is already gone.
 */
export function moveInto(node: HTMLElement, target: HTMLElement | null) {
  const home = document.createComment('lent header');
  node.parentNode?.insertBefore(home, node);
  let at: HTMLElement | null = null;
  const me = {
    node,
    show(inSlot: boolean) {
      if (inSlot && at) {
        if (node.parentNode !== at) at.appendChild(node);
      } else if (home.parentNode) {
        if (node.previousSibling !== home) home.parentNode.insertBefore(node, home.nextSibling);
      } else {
        node.remove();
      }
    }
  };

  function place(next: HTMLElement | null) {
    if (next === at && (!next || node.parentNode === next || askers.get(next)?.includes(me))) return;
    const was = at;
    at = next;
    if (was) {
      askers.set(was, (askers.get(was) ?? []).filter((a) => a !== me));
      settle(was);
    }
    if (next) {
      askers.set(next, [...(askers.get(next) ?? []).filter((a) => a !== me), me]);
      settle(next);
    } else {
      me.show(false);
    }
  }

  place(target);
  return {
    update: place,
    destroy() {
      place(null);
      home.remove();
    }
  };
}

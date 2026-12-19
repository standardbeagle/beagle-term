/**
 * The window's one messages popover: whose unread messages it shows, and where it was opened from. Every mark (CountMark)
 * and every menu line that offers the messages opens it here.
 */
export interface MessagesOwner {
  processId: string;
  /** What the terminal is called, said on each message when the popover is about several. */
  name: string;
}

export interface MessagesTarget {
  /** The terminals it is about: one, or a desktop's. */
  owners: readonly MessagesOwner[];
  title: string;
  anchor: { left: number; top: number; right: number; bottom: number };
  /** What gets the focus back when it closes. */
  from: HTMLElement | null;
}

function createMessagesPopover() {
  let target = $state.raw<MessagesTarget | null>(null);
  return {
    get target(): MessagesTarget | null {
      return target;
    },
    open(owners: readonly MessagesOwner[], title: string, from: HTMLElement | null) {
      if (owners.length === 0) return;
      const r = from?.getBoundingClientRect();
      // A mark inside a tree row or an icon cannot hold the focus: the row it is on takes it back.
      const focusable = from?.closest<HTMLElement>('button, [tabindex]') ?? null;
      target = {
        owners, title, from: focusable,
        anchor: r ? { left: r.left, top: r.top, right: r.right, bottom: r.bottom } : { left: 0, top: 0, right: 0, bottom: 0 }
      };
    },
    close() {
      target = null;
    }
  };
}

export const messagesPopover = createMessagesPopover();

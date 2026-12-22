/**
 * A host's answer to "what do you have?" and what it announces reach a page by two ways nothing orders (AGENTS.md, "A command's
 * output can arrive before the frame that says which pane it belongs to"), so a listing can be from before a change the page has
 * already heard. For records that carry no revision, the change's word stands: whatever was announced while the listing was out is
 * left as it is. Feeds with revisions compare those instead (posts), and the desktops ask again (desktop-sync). Model
 * `listing-older-than-a-change`.
 */
export interface PushedMeanwhile {
  /** Something was announced about `key`. */
  heard(key: string): void;
  /** A listing is asked for. The returned function ends it: what was announced since. */
  asking(): () => ReadonlySet<string>;
}

export function createPushedMeanwhile(): PushedMeanwhile {
  const out = new Set<Set<string>>();
  return {
    heard(key) {
      for (const since of out) since.add(key);
    },
    asking() {
      const since = new Set<string>();
      out.add(since);
      return () => {
        out.delete(since);
        return since;
      };
    }
  };
}

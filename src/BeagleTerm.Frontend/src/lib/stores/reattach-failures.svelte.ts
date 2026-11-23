/**
 * The last reattach failure per detached desktop (spec v11 §4.4, "Reattach failed"): the Not-open
 * row says it failed and why, and its action reads "Try again" until a new attempt starts.
 *
 * Kept beside the detached list rather than on its entries: the list is replaced whole by every
 * `desktop:layout` / restore, and a failure is a fact about this window's last attempt, not about
 * the desktop. A toast still fires — this is what is left on the row once the toast has gone.
 */
function createReattachFailures() {
  let failures = $state<Record<string, string>>({});

  return {
    get(id: string): string | undefined {
      return failures[id];
    },
    set(id: string, message: string) {
      failures = { ...failures, [id]: message };
    },
    clear(id: string) {
      if (!(id in failures)) return;
      const { [id]: _gone, ...rest } = failures;
      failures = rest;
    },
    reset() {
      failures = {};
    }
  };
}

export const reattachFailures = createReattachFailures();

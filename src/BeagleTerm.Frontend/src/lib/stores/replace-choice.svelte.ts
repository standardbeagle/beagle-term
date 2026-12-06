/**
 * The choice before replacing older session servers: when, and at what cost.
 *
 * Replacing a host's session server stops every terminal running on it — agents mid-task included. So nothing replaces
 * a server with live terminals until the user has seen, per host, what would stop (the DAEMON's preview: its terminals,
 * their activity states, the counts — `connection:replacePreview`, never recomputed here) and picked one of:
 *
 * - **Replace when idle** (the default): the daemon replaces it once no terminal on it is working or waiting for input,
 *   with no deadline. Shown in the Inbox and on the host row until it runs; cancellable.
 * - **Replace now — stops N terminals**: the daemon warns every terminal and proceeds after its grace.
 * - **Keep older server**.
 *
 * A set of hosts with nothing running on any of them is replaced at once, without asking: there is nothing to warn.
 * Every Replace / Replace all / Retry in the window comes here (`ask`), so the rule has one place.
 */
import { flushSync } from 'svelte';
import { connectionStore } from './connection.svelte';
import { hostLabelOf } from '$lib/utils/host-name';
import { needsChoice, plannedReplaces, type ReplaceChoiceHost, type ReplaceWhen } from '$lib/utils/server-replacement';

export type ReplaceChoice = ReplaceWhen | 'keep';

function createReplaceChoiceStore() {
  /** The hosts the open dialog asks about; null when it is closed. */
  let hosts = $state<ReplaceChoiceHost[] | null>(null);
  /** Hosts whose previews are being fetched (the button that asked shows it is busy). */
  let checking = $state(false);
  let asking = 0;

  /**
   * Replace these hosts' older servers — after asking, unless nothing runs on any of them. Resolves once the dialog is
   * up or the replace has been sent.
   */
  async function ask(keys: readonly string[]): Promise<void> {
    const unique = [...new Set(keys.filter(Boolean))];
    if (unique.length === 0) return;
    const mine = ++asking;
    checking = true;
    flushSync();
    const previews = await Promise.all(unique.map(async (key) => {
      const { preview, error } = await connectionStore.previewReplace(key);
      const host: ReplaceChoiceHost = { key, label: hostLabelOf(key), preview };
      if (error) host.error = error;
      return host;
    }));
    // A second ask while this one was fetching wins.
    if (mine !== asking) return;
    checking = false;
    if (!needsChoice(previews)) {
      // Nothing is running anywhere: nothing to warn, nothing to wait for.
      hosts = null;
      connectionStore.replaceOlderServers(previews.map((h) => ({ key: h.key, when: 'now' as const })));
      flushSync();
      return;
    }
    hosts = previews;
    flushSync();
  }

  /** The user's answer, applied to every host the dialog lists. */
  function choose(choice: ReplaceChoice): void {
    const asked = hosts;
    hosts = null;
    flushSync();
    if (!asked) return;
    if (choice === 'keep') {
      for (const h of asked) connectionStore.dismissOlderServer(h.key);
      return;
    }
    connectionStore.replaceOlderServers(plannedReplaces(asked, choice));
  }

  /** Esc / close: nothing is replaced and nothing is dismissed — the offer stays where it was. */
  function close(): void {
    hosts = null;
    flushSync();
  }

  return {
    get hosts(): readonly ReplaceChoiceHost[] | null {
      return hosts;
    },
    get checking(): boolean {
      return checking;
    },
    ask,
    choose,
    close,
    /** Test seam. */
    reset() {
      hosts = null;
      checking = false;
      asking++;
    }
  };
}

export const replaceChoice = createReplaceChoiceStore();

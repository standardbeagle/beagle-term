/**
 * tests/Statewalk/models/window/panel-clipboard-permission.kdl against the real store of sites that may read the clipboard, over the
 * real message bus. This plays the backend, which stores the sites and holds the answer to a page's read until the model gives it; the
 * clipboard; the panel; and the other window, which takes a site back with no word to this one.
 */
import { browserClipboard, type PanelPage } from '$lib/stores/browser-clipboard.svelte';
import type { Scenario, ScenarioHost } from './scenarios';

export const fixture = 'one-panel-two-sites';

export function start({ link }: ScenarioHost): Scenario {
  const id = crypto.randomUUID();
  const site = (name: string) => `https://${name}.example`;
  const proxy = (name: string) => `http://127.0.0.1/${name}`;
  const page: { -readonly [K in keyof PanelPage]: PanelPage[K] } = { id, proxyBase: proxy('first'), targetOrigin: site('first') };
  const stored = new Map<string, string>();
  let everAllowed = false;

  /** Lookups for the first site's read, answered when the model says so; every other one is answered at once. */
  const held: (() => void)[] = [];
  let hold = true;
  let giveText: ((text: string) => void) | null = null;
  let first = 'None';
  let second = 'None';

  link.sent = ({ type, payload }) => {
    const key = String(payload.key);
    if (type === 'ui:pref:set') stored.set(key, String(payload.value));
    if (type !== 'ui:pref:get') return;
    const reply = () => link.deliver({ type: 'ui:pref:value', payload: { correlationId: payload.correlationId, key, value: stored.get(key) ?? null } });
    if (hold) held.push(reply);
    else reply();
  };
  const atOnce = (act: () => void) => {
    hold = false;
    act();
    hold = true;
  };
  const read = (clipboard: () => Promise<string>, done: (text: string | null) => void) =>
    void browserClipboard.read(page, page.proxyBase, true, clipboard).then(done);
  const lookedUp = () => held.shift()!();
  const textCame = () => giveText!('copied');

  const actions: Record<string, () => void> = {
    allow: () => {
      everAllowed = true;
      atOnce(() => void browserClipboard.allow(id, browserClipboard.ask(id)!.site));
    },
    takeBack: () => stored.clear(),
    moveOn: () => {
      page.proxyBase = proxy('second');
      page.targetOrigin = site('second');
    },
    dismiss: () => browserClipboard.closeBar(id),
    try: () => {
      first = 'Open';
      giveText = null;
      read(
        () => new Promise((resolve) => { giveText = resolve; }),
        (text) => { first = text === null ? 'Refused' : text === 'copied' ? 'Given' : `Other(${text})`; }
      );
    },
    findNone: lookedUp,
    findNoneGone: lookedUp,
    findYes: lookedUp,
    haveText: textCame,
    haveTextGone: textCame,
    give: lookedUp,
    drop: lookedUp,
    trySecond: () => atOnce(() => read(async () => 'copied', (text) => { second = text === null ? 'Refused' : 'Given'; }))
  };

  const bar = () => {
    const ask = browserClipboard.ask(id);
    if (!ask) return 'Nothing';
    if (ask.site === site('second') && ask.state === 'asked') return 'AsksSecond';
    if (ask.site !== site('first') || ask.state === 'not-saved') return `Other(${ask.site} ${ask.state})`;
    return ask.state === 'allowed' ? 'SaysAllowed' : 'AsksFirst';
  };

  return {
    perform(action) {
      actions[action]?.();
      return action in actions;
    },
    observe(instance) {
      if (instance === 'yes') return stored.get(`browser.clipboard.${site('first')}`) === 'allowed' ? 'Allowed' : everAllowed ? 'TakenBack' : 'Blocked';
      if (instance === 'panel') return page.targetOrigin === site('first') ? 'First' : 'Second';
      if (instance === 'bar') return bar();
      if (instance === 'second') return second;
      if (first !== 'Open') return first;
      return held.length === 0 ? 'Reading' : giveText ? 'Checking' : 'LookingUp';
    }
  };
}

import { waitUntil } from './statewalk-io.mjs';

/**
 * A chat panel as the user has it: what can be done to it with the keyboard and the mouse, and what it shows. Both chats
 * are one shell (AiChat.svelte), so one class drives them; what is not the same stands here.
 */
const kinds = {
  claude: { command: '/claude', layer: '.claude-layer', asks: '.permission-card, .question-card', yes: 'Approve', no: 'Deny' },
  acp: { command: '/acp', layer: '.acp-layer', asks: '.acp-permission', yes: 'Allow', no: 'Reject' },
};

/** The adapters a models-browser node can name: the chat the model is held to. */
export const chatKinds = /** @type {(keyof typeof kinds)[]} */ (Object.keys(kinds));

/** Longer than the page drops presses for (HOLD_MS, question-hold.svelte.ts). */
const HOLD_MS = 800;

/** When a chat of a page was last told that it is attached. @type {WeakMap<import('@playwright/test').Page, number>} */
const lastAttach = new WeakMap();
/** From before the page is loaded: a socket that is open already is not handed out. @param {import('@playwright/test').Page} page */
export function watchAttaches(page) {
  page.on('websocket', (socket) => socket.on('framereceived', ({ payload }) => {
    if (/^\{"type":"(acp|process):attached"/.test(String(payload))) lastAttach.set(page, performance.now());
  }));
}

/**
 * What an agent in a turn says after the page lost and found its chat. A chat that hears nothing any more looks like one whose
 * agent works on, so only this shows it, and in the same step.
 */
export const STILL = 'Still at it.';
/**
 * What was said in a conversation, in order and without the cursor of an answer that still comes, and how often its agent said STILL.
 * @param {{ by: string, text: string }[]} entries
 */
export function spoken(entries) {
  const texts = entries.filter((e) => e.by === 'user' || e.by === 'assistant').map((e) => e.text);
  return { words: texts.map((t) => t.replaceAll(STILL, '').replace(/▊$/, '').trim()).filter((t) => t !== ''), still: texts.join().split(STILL).length - 1 };
}

const front = '.desktop-content:not(.hidden) ';

export class Chat {
  /** @param {import('@playwright/test').Page} page @param {keyof typeof kinds} kind */
  constructor(page, kind) {
    this.page = page;
    this.kind = kind;
    this.panel = page.locator(`${front}[data-testid="agent-host"] ${kinds[kind].layer} .ai-chat`);
    this.rows = page.locator('.children[data-active] [data-testid="process-row"][data-process-type="agent"]');
    this.composer = this.panel.locator('.input-area textarea');
  }

  /** Types the chat's command and waits until it takes a message. */
  async open() {
    const line = this.page.locator(`${front}.command-input textarea`);
    await line.fill(kinds[this.kind].command);
    await line.press('Enter');
    await waitUntil('the chat to take a message', () => this.shows(), (s) => s !== null && s.takesMessages, 30_000);
  }

  /** The same where it is the only chat, with the agent that came with it. @param {import('./agents.mjs').Agents} agents */
  async openWith(agents) {
    await this.open();
    return agents.only();
  }

  /** The chat in front, if there is one, is put away, and the shell takes a command. */
  async toShell() {
    if (await this.panel.count() > 0) await this.putAway();
    await this.page.locator(`${front}.command-input textarea[placeholder*="Enter command"]`).waitFor();
  }

  /** The panel's close button: the chat goes on, away from the front. */
  async putAway() {
    await this.panel.getByTestId('chat-close').click();
    await waitUntil('the chat to be away', () => this.panel.count(), (n) => n === 0);
  }

  /** The user goes to another desktop, and comes back when it is there. */
  async otherDesktopAndBack() {
    const tabs = this.page.locator('#rail-panel-sessions .tab-bar .tab');
    const n = await tabs.count();
    if (n === 1) {
      await this.page.locator('.tab-new').first().click();
      const named = this.page.getByTestId('new-desktop-prompt');
      await named.waitFor();
      await this.page.keyboard.press('Escape');
      await named.waitFor({ state: 'detached' });
    }
    await waitUntil('another desktop', () => tabs.count(), (now) => now === Math.max(2, n));
    await tabs.nth(1).click();
    await waitUntil('the other desktop to show', () => tabs.nth(1).getAttribute('class'), (c) => /\bactive\b/.test(c ?? ''));
    await tabs.nth(0).click();
    await this.unfold();
  }

  /** The rail folds a desktop's rows away after a reload; the user unfolds them with the arrow key. */
  async unfold() {
    const desk = this.page.locator('[role="treeitem"][aria-selected="true"]');
    await waitUntil('the rows of the desktop to show', async () => {
      if (await desk.getAttribute('aria-expanded') === 'false') await desk.press('ArrowRight');
      return desk.getAttribute('aria-expanded');
    }, (open) => open !== 'false');
  }

  /**
   * Takes the page's link or its server away, and is over once the chats attached again to agents that still run. Before that
   * the page shows what it had, and right after it reads the conversation again. One that never attaches is for the next
   * look at the page to show, so it isn't an error here.
   * @param {() => Promise<unknown>} lose @param {boolean} attaches whether an agent runs on, so that a chat attaches again
   */
  async linkLost(lose, attaches) {
    const began = performance.now();
    await lose();
    if (!attaches) return;
    await waitUntil('the chats to attach again', () => performance.now() - Math.max(began, lastAttach.get(this.page) ?? 0),
      (quiet) => (lastAttach.get(this.page) ?? 0) > began && quiet > 150, 4_000)
      .catch((e) => console.error(`[browser] ${e.message}`));
  }

  /** The page's link to the backend drops; the page makes a new one by itself. */
  async dropLink() {
    await this.page.evaluate(() => {
      const w = /** @type {any} */ (window);
      w.__dropped = w.__beagleBackendSocket;
      w.__dropped.close();
    });
    await this.page.waitForFunction(() => {
      const w = /** @type {any} */ (window);
      return w.__beagleBackendSocket !== w.__dropped && w.__beagleBackendSocket?.readyState === WebSocket.OPEN;
    });
  }

  /** Reconnect, asked for by the user: the app counts from here how often its session server stopped, and gives up at the fifth time. */
  async reconnect() {
    await this.page.evaluate(() => /** @type {any} */ (window).__beagleBackendSocket
      .send(JSON.stringify({ type: 'connection:reconnect', payload: { connectionKey: 'local' } })));
  }

  /** The button of a chat whose agent is gone: Resume, or Start over where there is nothing to resume. */
  resume() { return this.panel.getByTestId('restart-recovered').click(); }

  /** Until what the page asked to be kept is kept, or a reload right now is another story than the model's. */
  async layoutKept() {
    const { waitForLayoutPersisted } = await import('../fixtures/layout-signals.ts');
    await waitForLayoutPersisted(this.page);
  }

  /** Until a page that was loaded again has brought back what was open. */
  async restored() {
    const { waitForRestoreSettled } = await import('../fixtures/layout-signals.ts');
    await waitForRestoreSettled(this.page);
    await this.unfold();
  }

  /** Enter queues while a turn runs, as in the app. @param {string} text @param {string} [key] */
  async say(text, key = 'Enter') {
    await this.composer.fill(text);
    await this.composer.press(key);
  }

  /** The Stop button. */
  stop() { return this.panel.getByTestId('chat-stop').click(); }

  /** Continue, where a stopped queue says why it waits. */
  goOn() { return this.panel.getByTestId('chat-queue-resume').click(); }

  /**
   * Presses a button of a prompt that waits (Send now, Remove). False when there is none to press.
   * @param {string} prompt @param {string} button
   */
  async onQueued(prompt, button) {
    const there = this.panel.getByTestId('chat-queue-item').getByRole('button', { name: `${button}: ${prompt}`, exact: true });
    if (await there.count() === 0) return false;
    await there.click();
    return true;
  }

  /** Until a press is taken: right after the page says that another question took this place, one is meant for the one before. */
  async pressesCount() {
    if (await this.page.locator('[data-testid="question-changed"].said').count() > 0) await this.page.waitForTimeout(HOLD_MS);
  }

  /**
   * Answers what the agent asks: the button for yes or no, or on a question its first choice and Send, or Cancel. False when
   * the card is not on screen. @param {string} name @param {boolean} yes
   */
  async answer(name, yes) {
    const card = this.panel.locator(kinds[this.kind].asks).filter({ hasText: `${name}.txt` });
    if (await card.count() === 0) return false;
    await this.pressesCount();
    const choice = card.getByRole('radio').first();
    if (await choice.count() === 0) await card.getByRole('button', { name: kinds[this.kind][yes ? 'yes' : 'no'], exact: true }).click();
    else if (!yes) await card.getByRole('button', { name: 'Cancel', exact: true }).click();
    else {
      await choice.check();
      await card.getByTestId('acp-question-submit').click();
    }
    return true;
  }

  /** Makes the running turn's calls visible: /claude lists them in the conversation, /acp in a fold that is opened. */
  async openWork() {
    if (this.kind === 'claude') return;
    const fold = this.panel.locator('[data-testid="turn-fold"].running').getByTestId('turn-fold-toggle');
    if (await fold.getAttribute('aria-expanded') === 'false') await fold.click();
  }

  /** Ends the agent and closes the panel with Ctrl+C: while a turn runs each press asks for its end, after that two of them close. */
  async end() {
    await waitUntil('the chat to close', async () => {
      if (await this.panel.count() === 0) return 0;
      await this.panel.press('Control+c');
      await this.page.waitForTimeout(30);
      return this.panel.count();
    }, (n) => n === 0);
  }

  /** Every chat of this desktop, one after the other. */
  async endAll() {
    await this.end();
    for (let left = await this.rows.count(); left > 0; left--) {
      await this.rows.first().click();
      await waitUntil('the chat to show', () => this.page.locator(`${front}[data-testid="agent-host"] .ai-chat`).count(), (n) => n > 0);
      await this.end();
    }
  }

  /** The errors that stand in the corner of the page, each with its title and text. */
  async errors() {
    const all = await this.page.locator('.toast-container .toast').filter({ has: this.page.locator('.toast-icon', { hasText: '✗' }) }).allInnerTexts();
    return all.map((text) => text.replace(/\s+/g, ' ').trim());
  }

  /** Takes them away, so that the next scenario does not fail for the last one's. */
  async dismissErrors() {
    const close = this.page.locator('.toast-container .toast-close');
    for (let left = await close.count(); left > 0; left--) await close.first().click();
  }

  /**
   * What a person sees of it, read in one go so that no two parts are of different moments; null when there is no panel.
   * @returns {Promise<{ status: string, working: boolean, takesMessages: boolean, offers: string, toolRuns: boolean,
   *   queued: string[], queueWaits: boolean,
   *   asks: { text: string, asker: boolean }[], entries: { by: string, text: string }[] } | null>}
   */
  shows() {
    return this.panel.evaluateAll(([root], asks) => {
      if (!root) return null;
      const text = (/** @type {Element | null | undefined} */ e) => (e?.textContent ?? '').replace(/\s+/g, ' ').trim();
      const status = text(root.querySelector('.chat-header .status'));
      const box = /** @type {HTMLTextAreaElement | null} */ (root.querySelector('.input-area textarea'));
      return {
        status,
        working: root.querySelector('[data-testid="chat-stop"]') !== null,
        takesMessages: !!box && !box.disabled && !status.includes('Starting'),
        offers: text(root.querySelector('[data-testid="restart-recovered"]:not([disabled])')),
        toolRuns: root.querySelector('.messages [data-testid="chat-work"][data-state="running"]') !== null
          || [...root.querySelectorAll('.messages [data-testid="turn-fold-row"] .row-time')].some((e) => text(e) === 'running'),
        queued: [...root.querySelectorAll('[data-testid="chat-queue-item"] .chip-text')].map(text),
        queueWaits: root.querySelector('[data-testid="chat-queue-resume"]') !== null,
        asks: [...root.querySelectorAll(asks)].map((e) => ({ text: text(e), asker: e.querySelector('[data-testid="permission-asked-by"]') !== null })),
        entries: [...root.querySelectorAll('.messages .message, .messages [data-testid="chat-interrupted"]')].map((e) => ({
          by: ['user', 'assistant', 'system', 'turn-fold-slot', 'work-slot'].find((c) => e.classList.contains(c)) ?? 'interrupted',
          text: text(e.querySelector('.message-content') ?? e),
        })),
      };
    }, kinds[this.kind].asks);
  }
}

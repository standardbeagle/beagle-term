import { waitUntil } from './statewalk-io.mjs';

/**
 * A chat panel as the user has it: what can be done to it with the keyboard and the mouse, and what it shows. Both chats
 * are one shell (AiChat.svelte), so one class drives them; what is not the same stands here.
 */
const kinds = {
  claude: { command: '/claude', layer: '.claude-layer' },
  acp: { command: '/acp', layer: '.acp-layer' },
};

/** The adapters a models-browser node can name: the chat the model is held to. */
export const chatKinds = /** @type {(keyof typeof kinds)[]} */ (Object.keys(kinds));

const front = '.desktop-content:not(.hidden) ';

export class Chat {
  /** @param {import('@playwright/test').Page} page @param {keyof typeof kinds} kind */
  constructor(page, kind) {
    this.page = page;
    this.kind = kind;
    this.panel = page.locator(`${front}${kinds[kind].layer} .ai-chat`);
    this.composer = this.panel.locator('.input-area textarea');
  }

  /** Types the chat's command and waits until it takes a message. */
  async open() {
    const line = this.page.locator(`${front}.command-input textarea`);
    await line.fill(kinds[this.kind].command);
    await line.press('Enter');
    await waitUntil('the chat to take a message', () => this.shows(), (s) => s !== null && s.takesMessages, 30_000);
  }

  /** Enter queues while a turn runs, as in the app. @param {string} text @param {string} [key] */
  async say(text, key = 'Enter') {
    await this.composer.fill(text);
    await this.composer.press(key);
  }

  /** Presses Stop in the header. */
  async stop() { await this.panel.getByTestId('chat-stop').click(); }

  /** Presses a button of the request the chat shows. @param {'Approve' | 'Deny'} button */
  async answer(button) {
    await this.panel.locator('.permission-card').getByRole('button', { name: button, exact: true }).click();
  }

  /** Ends the agent and closes the panel, as Ctrl+C twice does. */
  async end() {
    for (let press = 0; press < 6 && await this.panel.count() > 0; press++) await this.panel.press('Control+c');
    await waitUntil('the chat to close', () => this.panel.count(), (n) => n === 0);
  }

  /**
   * What a person sees of it, read in one go so that no two parts are of different moments; null when there is no panel.
   * @returns {Promise<{ status: string, working: boolean, takesMessages: boolean, asks: string[], entries: { by: string, text: string }[] } | null>}
   */
  shows() {
    return this.panel.evaluateAll(([root]) => {
      if (!root) return null;
      const text = (/** @type {Element | null | undefined} */ e) => (e?.textContent ?? '').replace(/\s+/g, ' ').trim();
      const status = text(root.querySelector('.chat-header .status'));
      const box = /** @type {HTMLTextAreaElement | null} */ (root.querySelector('.input-area textarea'));
      return {
        status,
        working: root.querySelector('[data-testid="chat-stop"]') !== null,
        takesMessages: !!box && !box.disabled && !status.includes('Starting'),
        /** The files of the permission requests on the screen. */
        asks: [...root.querySelectorAll('.permission-card .tool-path')].map(text),
        entries: [...root.querySelectorAll('.messages .message, .messages [data-testid="chat-interrupted"]')].map((e) => ({
          by: ['user', 'assistant', 'system', 'turn-fold-slot', 'work-slot'].find((c) => e.classList.contains(c)) ?? 'interrupted',
          text: text(e.querySelector('.message-content') ?? e),
        })),
      };
    });
  }
}

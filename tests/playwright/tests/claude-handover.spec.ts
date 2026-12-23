// e2e: windows: not yet tried on Linux
/**
 * A /claude chat hands over to a terminal and comes back (design §4.5, D8), against the mock CLI
 * (`fixtures/mock-claude.js`): in a terminal, with neither stream-json nor --print, the mock runs a line-mode
 * stand-in for the interactive CLI — it names the conversation it resumed, echoes each line ("You said: …"),
 * answers /rewind and exits on /exit.
 *
 * What it proves through the real window: "Open in terminal" ends the chat's CLI and opens `claude --resume`
 * beside the chat; the chat shows "Continuing in a terminal" with Back to chat disabled while the terminal
 * lives; once the terminal exits Back to chat is enabled, and the chat comes back with its transcript and
 * continues the same conversation.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  resetAppState, textarea, claudeChat, chatHeader, chatMessages, typeInXtermIn, readXtermContentIn
} from '../fixtures';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

async function openClaude(p: Page) {
  await textarea(p).fill('/claude');
  await textarea(p).press('Enter');
  await expect(claudeChat(p), 'Claude panel did not open').toBeVisible({ timeout: 8_000 });
  await expect(chatHeader(p), 'the CLI never sent its init').not.toContainText('Starting...', { timeout: 20_000 });
  await expect(p.locator('.input-area textarea'), 'Claude chat input never became enabled').toBeEnabled({ timeout: 10_000 });
}

async function say(p: Page, text: string) {
  const input = claudeChat(p).locator('.input-area textarea');
  await expect(input).toBeEnabled({ timeout: 10_000 });
  await input.fill(text);
  await input.press('Enter');
}

const openInTerminal = (p: Page) => claudeChat(p).getByTestId('claude-open-terminal');
const backToChat = (p: Page) => claudeChat(p).getByTestId('restart-recovered');

/** The label OverlayStack gives the handover's terminal block, in the chat owner's transcript. */
const TERMINAL_LABEL = 'claude (continued from chat)';
/**
 * The pane beside the chat that holds the handover's terminal: by its block's header when drawn live (whose text
 * may be the daemon's name for the program), by the label as a strip's last line when shrunk.
 */
const terminalPane = (p: Page) => {
  const panes = p.locator('.desktop-content:not(.hidden) [data-testid="layout-pane"]');
  // The header's title tooltip starts with the command as run (the title itself is the tile-title template's).
  return panes.filter({ has: p.locator(`[data-testid="tile-title"][title^="${TERMINAL_LABEL}"]`) })
    .or(panes.filter({ hasText: TERMINAL_LABEL }));
};
/** The handover's terminal block itself — never whichever xterm comes first on the desktop. */
const terminalBlock = (p: Page) =>
  terminalPane(p).locator('.execution-block').filter({
    has: p.locator(`.command-header [data-testid="tile-title"][title^="${TERMINAL_LABEL}"]`)
  });

/**
 * Records the page's `process:handover` WebSocket frames, both ways, from now on: the page's socket is open
 * before the test, so it is caught on its next send.
 */
async function recordHandoverFrames(p: Page) {
  await p.evaluate(() => {
    const w = window as unknown as { __handoverFrames?: string[]; __handoverHooked?: boolean };
    w.__handoverFrames = [];
    document.addEventListener('click', (ev) => {
      const t = ev.target as HTMLElement | null;
      if (t?.closest?.('[data-testid="restart-recovered"]')) w.__handoverFrames?.push(`click on Back to chat (disabled=${(t.closest('button') as HTMLButtonElement | null)?.disabled})`);
    }, { capture: true });
    const describe = (ev: Event) => {
      const t = ev.target as HTMLElement | null;
      const b = document.querySelector('[data-testid="restart-recovered"]')?.getBoundingClientRect();
      const pe = ev as PointerEvent;
      return `${ev.type} at ${pe.clientX},${pe.clientY} on <${t?.tagName?.toLowerCase()} class="${String(t?.className ?? '').slice(0, 60)}"> button at ${b ? `${Math.round(b.x)},${Math.round(b.y)} ${Math.round(b.width)}x${Math.round(b.height)}` : 'gone'}`;
    };
    for (const type of ['pointerdown', 'pointerup', 'click']) {
      document.addEventListener(type, (ev) => { w.__handoverFrames?.push(describe(ev)); }, { capture: true });
    }
    if (w.__handoverHooked) return;
    w.__handoverHooked = true;
    const original = WebSocket.prototype.send;
    const watched = new WeakSet<WebSocket>();
    WebSocket.prototype.send = function (this: WebSocket, data: Parameters<WebSocket['send']>[0]) {
      (w as unknown as { __framesSent?: number }).__framesSent = ((w as unknown as { __framesSent?: number }).__framesSent ?? 0) + 1;
      if (typeof data === 'string' && data.includes('process:handover')) w.__handoverFrames?.push(`> ${data.slice(0, 400)}`);
      if (!watched.has(this)) {
        watched.add(this);
        this.addEventListener('message', (ev) => {
          if (typeof ev.data === 'string' && ev.data.includes('process:handover')) w.__handoverFrames?.push(`< ${ev.data.slice(0, 400)}`);
        });
      }
      return original.call(this, data);
    };
  });
}

const handoverFrames = (p: Page) =>
  p.evaluate(() => (window as unknown as { __handoverFrames?: string[] }).__handoverFrames ?? []);

test('hands over to a terminal for /rewind and comes back', async ({ localPage: page }) => {
  await openClaude(page);
  await say(page, 'before-terminal');
  await expect(chatMessages(page)).toContainText('Echo: before-terminal', { timeout: 15_000 });

  await expect(openInTerminal(page), 'Open in terminal is enabled once the conversation exists').toBeEnabled({ timeout: 10_000 });
  await openInTerminal(page).click();

  // The chat stands aside with its notice; Back to chat waits for the terminal.
  await expect(claudeChat(page)).toContainText('Continuing in a terminal', { timeout: 20_000 });
  await expect(backToChat(page)).toHaveText('Back to chat');
  await expect(backToChat(page)).toBeDisabled();

  // The terminal opened beside the chat, drawn live (not shrunk to a strip), and resumed the same conversation.
  await expect(terminalPane(page), 'no pane beside the chat holds the handover terminal').toBeVisible({ timeout: 20_000 });
  await expect(terminalPane(page), 'the terminal\'s pane is a strip or text glance, not a live terminal')
    .toHaveAttribute('data-pane-mode', 'live', { timeout: 10_000 });
  const block = terminalBlock(page);
  await expect(block.locator('.xterm'), 'the handover block never drew a terminal').toBeVisible({ timeout: 20_000 });
  await expect.poll(() => readXtermContentIn(block), {
    timeout: 20_000,
    message: 'the terminal never showed `claude --resume` (the mock\'s interactive mode) naming the resumed conversation'
  }).toContain('(resumed)');
  await typeInXtermIn(page, block, '/rewind');
  await expect.poll(() => readXtermContentIn(block), { timeout: 10_000, message: 'the terminal did not answer /rewind' })
    .toContain('Rewound');
  await typeInXtermIn(page, block, '/exit');

  // The daemon says the terminal exited: Back to chat is enabled.
  await expect(backToChat(page), 'Back to chat after the terminal exited').toBeEnabled({ timeout: 20_000 });
  await recordHandoverFrames(page);
  const consoleLines: string[] = [];
  page.on('console', (m) => { if (m.text().includes('claude-handover') || m.type() === 'error') consoleLines.push(m.text().slice(0, 400)); });
  page.on('pageerror', (err) => consoleLines.push(`pageerror: ${err.message}`));
  await backToChat(page).click();

  // The chat is back, with its transcript, and the conversation goes on.
  await expect(chatMessages(page)).toContainText('Echo: before-terminal', { timeout: 20_000 });
  try {
    await expect(chatMessages(page)).toContainText('Continued in a terminal', { timeout: 20_000 });
  } catch (e) {
    // Says which hop lost Back to chat: never sent, sent and unanswered, or answered and not reopened.
    throw new Error(`${(e as Error).message}\nprocess:handover frames after the click:\n${(await handoverFrames(page)).join('\n') || '(none)'}\nconsole:\n${consoleLines.join('\n') || '(none)'}\nframes sent since the hook: ${await page.evaluate(() => (window as unknown as { __framesSent?: number }).__framesSent ?? 0)}\nchats on the page: ${await page.locator('[data-testid="restart-recovered"]').count()}`);
  }
  await expect(chatMessages(page)).not.toContainText('could not resume the conversation');
  await say(page, 'after-terminal');
  await expect(chatMessages(page)).toContainText('Echo: after-terminal', { timeout: 15_000 });
});

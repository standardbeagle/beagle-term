// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const read = vi.hoisted(() => ({ reply: null as unknown, asked: [] as unknown[][] }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (...args: unknown[]) => { read.asked.push(args); return read.reply ? Promise.resolve(read.reply) : new Promise(() => {}); }
}));

import { mount, unmount, flushSync, tick } from 'svelte';
import PermissionDialog from './PermissionDialog.svelte';
import { ACCEPT_EDITS, ASK_EACH_EDIT, type ClaudePermissionRequest } from '$lib/utils/claude-messages';

let mounted: ReturnType<typeof mount> | null = null;
let chat: HTMLElement;
let box: HTMLTextAreaElement;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  read.reply = null;
  read.asked.length = 0;
});

/** In a chat with a message box, as the user has it. */
function render(request: ClaudePermissionRequest, more: Record<string, unknown> = {}) {
  const onAnswer = vi.fn();
  document.body.innerHTML = '<div class="ai-chat" tabindex="-1"><div class="input-area"><textarea></textarea></div></div>';
  chat = document.querySelector<HTMLElement>('.ai-chat')!;
  box = document.querySelector('textarea')!;
  mounted = mount(PermissionDialog, { target: chat, props: { request, onAnswer, sessionManagerId: 'sm-1', ...more } });
  flushSync();
  return { target: chat, onAnswer };
}

async function settle() {
  for (let i = 0; i < 4; i++) await tick();
  flushSync();
}
const by = (id: string) => chat.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const button = (text: string) => [...chat.querySelectorAll('button')].find((b) => b.textContent!.includes(text))!;
const card = () => chat.querySelector<HTMLElement>('.permission-overlay')!;
/** A key pressed and let go where the keyboard is. */
function press(key: string, init: KeyboardEventInit = {}) {
  const at = document.activeElement!;
  at.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init }));
  flushSync();
  (at.isConnected ? at : document.body).dispatchEvent(new KeyboardEvent('keyup', { key, bubbles: true }));
}
const altA = () => press('a', { code: 'KeyA', altKey: true });

const base: ClaudePermissionRequest = { tool: 'Bash', requestId: 'r', input: { command: 'touch x' }, description: 'touch x' };
const rule = (ruleContent: string): ClaudePermissionRequest['sessionGrants'] =>
  [{ type: 'addRules', behavior: 'allow', rules: [{ toolName: 'Bash', ruleContent }], destination: 'session' }];
const edit: ClaudePermissionRequest = {
  tool: 'Edit', requestId: 'e', path: '/w/a.ts', input: { file_path: '/w/a.ts', old_string: 'b', new_string: 'B' }, offersAcceptEdits: true
};
const plan: ClaudePermissionRequest = { tool: 'ExitPlanMode', requestId: 'p', input: { plan: '# Goal\n\n- first\n- second' } };

describe('PermissionDialog', () => {
  it('offers Always allow when the CLI suggested a rule, and says on the card what it covers', () => {
    const { onAnswer } = render({ ...base, input: { command: 'npm test' }, sessionGrants: rule('npm test *') });
    expect(by('permission-scope')!.textContent).toContain('every command that begins with “npm test”, until this session ends');
    by('permission-always')!.click();
    expect(onAnswer).toHaveBeenCalledWith({ allow: true, grants: rule('npm test *') });
  });

  it('hides nothing of a rule it would allow', () => {
    render({ ...base, sessionGrants: rule('touch \u202ex') });
    expect(by('permission-scope')!.textContent).toContain('touch ⟨U+202E⟩x');
  });

  it('has no Always allow when there is nothing to grant', () => {
    render(base);
    expect(by('permission-always')).toBeNull();
  });

  it('shows the whole command with what Claude says it is for, hidden characters made visible', () => {
    render({ ...base, input: { command: 'echo ok\r\u001b[2Krm -rf /\nsecond line' }, purpose: 'Say ok' });
    expect(by('permission-command')!.textContent).toBe('echo ok␍␛[2Krm -rf /\nsecond line');
    expect(by('permission-purpose')!.textContent).toContain('Say ok');
  });

  it('shows everything else the call would do, and warns when it leaves the sandbox', () => {
    render({ ...base, input: { command: 'touch x', description: 'Touch', timeout: 5000, dangerouslyDisableSandbox: true }, purpose: 'Touch' });
    expect([...by('permission-rest')!.children].map((d) => d.textContent!.trim())).toEqual(['timeout: 5000', 'dangerouslyDisableSandbox: true (runs without the sandbox)']);
    expect(by('permission-rest')!.querySelector('.risky')!.textContent).toContain('Sandbox');
  });

  it('shows what a tool it does not know is called with', () => {
    render({ tool: 'mcp__db__run', requestId: 'm', input: { query: 'drop\u202e table', force: true }, description: 'Run' });
    expect(by('permission-rest')!.textContent).toMatch(/query: drop⟨U\+202E⟩ table.*force: true/);
  });

  it('says the path of a file once', () => {
    const { target } = render({ tool: 'Read', requestId: 'f', path: '/w/a.png', input: { file_path: '/w/a.png' }, description: '/w/a.png' });
    expect(target.querySelector('.request')!.textContent!.match(/a\.png/g)).toHaveLength(1);
  });

  it('shows what else a plan asks for', () => {
    render({ ...plan, input: { ...plan.input, allowedPrompts: [{ tool: 'Bash', prompt: 'run tests' }] } });
    expect(by('permission-rest')!.textContent).toMatch(/allowedPrompts:.*run tests/s);
  });

  describe('for a change of a file', () => {
    it('draws only the changed part of a very long line, and says what it leaves out', async () => {
      const long = 'a'.repeat(5000);
      read.reply = { ok: true, value: { content: `${long}b${long}\n`, isNew: false } };
      const { target } = render(edit);
      await settle();
      const added = target.querySelector('.row.added .text')!;
      expect(added.textContent).toMatch(/^4,900 characters before this a{100}Ba{899} 4,101 characters after this$/);
      by('change-all')!.click();
      flushSync();
      expect(target.querySelector('.row.added .text')!.textContent).toHaveLength(10_001);
    });

    it('shows the lines it changes with their numbers, read on the agent\'s host', async () => {
      read.reply = { ok: true, value: { content: 'a\nb\nc\n', isNew: false } };
      const { target } = render(edit);
      expect(by('change-loading')).not.toBeNull();
      await settle();
      expect(read.asked[0].slice(0, 2)).toEqual(['file:read', { path: '/w/a.ts', sessionId: 'sm-1' }]);
      expect([...target.querySelectorAll('.row')].map((r) => r.textContent!.replace(/\s+/g, ' ').trim())).toEqual(['11 a', '2 −b', '2 +B', '33 c']);
      expect(by('change-size')!.textContent).toBe('+1 −1, 2 lines changed');
    });

    it('says why there is nothing to show, and shows no lines', async () => {
      read.reply = { ok: true, value: { content: 'other\n', isNew: false } };
      const { target } = render(edit);
      await settle();
      expect(by('change-refused')!.textContent).toContain('does not match the file as it is now');
      expect(target.querySelector('.row')).toBeNull();
    });

    it('never takes the text of a file for markup', async () => {
      read.reply = { ok: true, value: { content: '', isNew: true } };
      const { target } = render({ ...edit, tool: 'Write', input: { file_path: '/w/a.ts', content: '<img src=x>\u202e' } });
      await settle();
      expect(target.querySelector('img')).toBeNull();
      expect(target.querySelector('.row')!.textContent).toContain('<img src=x>⟨U+202E⟩');
      expect(by('change-size')!.textContent).toContain('New file');
    });

    it('accepts edits for the session, and says how far that goes', () => {
      const { onAnswer } = render(edit);
      expect(by('permission-scope')!.textContent).toMatch(/Accept edits for this session:.*deletes files in its working folder and any folder added to it.*until this session ends/);
      button('Accept edits').click();
      expect(onAnswer).toHaveBeenCalledWith({ allow: true, grants: ACCEPT_EDITS });
    });
  });

  describe('for a plan', () => {
    it('says what is different from the version before', () => {
      const { target } = render(plan, { planBefore: '# Goal\n\n- first' });
      expect(by('plan-change')).not.toBeNull();
      expect(target.querySelector('.row.added')!.textContent).toContain('- second');
    });

    it('goes on by itself, or asks for each edit, and never skips every question', () => {
      const { onAnswer } = render(plan);
      button('Approve and accept edits').click();
      button('Approve and ask for each edit').click();
      expect(onAnswer.mock.calls).toEqual([[{ allow: true, grants: ACCEPT_EDITS }], [{ allow: true, grants: ASK_EACH_EDIT }]]);
      expect(JSON.stringify(onAnswer.mock.calls)).not.toContain('bypass');
    });

    it('is sent back with what should change', async () => {
      const { onAnswer } = render(plan);
      button('Change the plan').click();
      await settle();
      const reason = by('permission-reason') as HTMLTextAreaElement;
      expect(document.activeElement).toBe(reason);
      expect((button('Ask for this change') as HTMLButtonElement).disabled).toBe(true);
      reason.value = 'lower case too';
      reason.dispatchEvent(new Event('input', { bubbles: true }));
      flushSync();
      button('Ask for this change').click();
      expect(onAnswer).toHaveBeenCalledWith({ allow: false, reason: 'lower case too' });
    });
  });

  describe('a no', () => {
    async function explain(text: string) {
      button('Give a reason').click();
      await settle();
      const reason = by('permission-reason') as HTMLTextAreaElement;
      reason.value = text;
      reason.dispatchEvent(new Event('input', { bubbles: true }));
      flushSync();
    }

    it('is one key', () => {
      const { onAnswer } = render(base);
      altA();
      press('Escape');
      expect(onAnswer).toHaveBeenCalledExactlyOnceWith({ allow: false });
    });

    it('can say why: Enter in its box sends the no, and never approves', async () => {
      const { onAnswer } = render(base);
      await explain('');
      press('Enter');
      press('1');
      expect(onAnswer).not.toHaveBeenCalled();
      await explainMore('use pnpm');
      press('Enter');
      expect(onAnswer).toHaveBeenCalledExactlyOnceWith({ allow: false, reason: 'use pnpm' });

      async function explainMore(text: string) {
        const reason = by('permission-reason') as HTMLTextAreaElement;
        reason.value = text;
        reason.dispatchEvent(new Event('input', { bubbles: true }));
        flushSync();
      }
    });

    it('sends the written reason with the Deny button too', async () => {
      const { onAnswer } = render(base);
      await explain('use pnpm');
      by('permission-deny')!.click();
      expect(onAnswer).toHaveBeenCalledExactlyOnceWith({ allow: false, reason: 'use pnpm' });
    });

    it('is not said by a key that belongs to an input method', async () => {
      const { onAnswer } = render(base);
      await explain('使');
      press('Escape', { isComposing: true });
      press('Enter', { keyCode: 229 } as KeyboardEventInit);
      expect(onAnswer).not.toHaveBeenCalled();
    });

    it('nobody waits for any more leaves the message box alone', async () => {
      render(base);
      box.focus();
      altA();
      await explain('use pn');
      const m = mounted!;
      mounted = null;
      void unmount(m);
      expect(document.activeElement).toBe(chat);
    });

    it('keeps the reason of one that did not arrive', () => {
      render(base, { failure: 'not sent', draft: 'use pnpm' });
      expect((by('permission-reason') as HTMLTextAreaElement).value).toBe('use pnpm');
    });
  });

  describe('the keyboard', () => {
    it('stays where it is until Alt+A, and is there again after the answer', async () => {
      const { onAnswer } = render(base);
      box.focus();
      press('1');
      press('Enter');
      expect(document.activeElement).toBe(box);
      expect(onAnswer).not.toHaveBeenCalled();
      altA();
      expect(document.activeElement).toBe(card());
      onAnswer.mockImplementation(() => { const m = mounted!; mounted = null; void unmount(m); });
      press('1');
      expect(onAnswer).toHaveBeenCalledExactlyOnceWith({ allow: true });
      await settle();
      expect(document.activeElement).toBe(box);
    });

    it('does not go back while the key that answered is still down', async () => {
      const { onAnswer } = render(base);
      onAnswer.mockImplementation(() => { const m = mounted!; mounted = null; void unmount(m); });
      box.focus();
      altA();
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
      await settle();
      expect(document.activeElement).not.toBe(box);
      window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape' }));
      expect(document.activeElement).toBe(box);
    });

    it('chooses by the number on each button', () => {
      const { onAnswer } = render({ ...base, sessionGrants: rule('touch x') });
      altA();
      for (const key of ['1', '2', '3']) press(key);
      expect(onAnswer.mock.calls.map(([a]) => a)).toEqual([{ allow: true }, { allow: true, grants: rule('touch x') }, { allow: false }]);
      expect([...chat.querySelectorAll('.actions button')].map((b) => b.textContent!.trim())).toEqual(['1Approve', '2Always allow', '3Deny', '4Give a reason…']);
    });

    it('approves with Enter only on the button that says so', () => {
      const { onAnswer } = render(base);
      altA();
      press('Enter');
      by('permission-deny')!.focus();
      press('Enter');
      expect(onAnswer).not.toHaveBeenCalled();
    });
  });
});

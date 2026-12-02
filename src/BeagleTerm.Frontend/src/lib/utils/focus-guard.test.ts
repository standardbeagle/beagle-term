// @vitest-environment happy-dom
import { describe, it, expect, afterEach } from 'vitest';
import { isTypingElsewhere } from './focus-guard';

function mount<T extends HTMLElement>(html: string, selector: string): T {
  const host = document.createElement('div');
  host.innerHTML = html;
  document.body.appendChild(host);
  return host.querySelector(selector) as T;
}

describe('isTypingElsewhere', () => {
  afterEach(() => {
    (document.activeElement as HTMLElement | null)?.blur?.();
    document.body.innerHTML = '';
  });

  it('a tab rename box keeps the keyboard from the command input', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    const rename = mount<HTMLInputElement>('<input class="tab-rename-input" type="text">', 'input');
    rename.focus();
    expect(isTypingElsewhere(own)).toBe(true);
  });

  it('a button in a modal dialog (the interview popup) keeps the keyboard too', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    const option = mount<HTMLButtonElement>('<div role="dialog" aria-modal="true"><button class="opt">A</button></div>', '.opt');
    option.focus();
    expect(isTypingElsewhere(own)).toBe(true);
  });

  it('nothing focused, or the input itself, is fair game', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    expect(isTypingElsewhere(own)).toBe(false);
    own.focus();
    expect(isTypingElsewhere(own)).toBe(false);
  });

  it('a terminal is not another text field: a finished TUI hands the keyboard back', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    const helper = mount<HTMLTextAreaElement>(
      '<div class="xterm"><textarea class="xterm-helper-textarea"></textarea></div>',
      'textarea'
    );
    helper.focus();
    expect(isTypingElsewhere(own)).toBe(false);
  });

  it('a button or checkbox is not typing', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    const button = mount<HTMLButtonElement>('<button>go</button>', 'button');
    button.focus();
    expect(isTypingElsewhere(own)).toBe(false);
    const box = mount<HTMLInputElement>('<input type="checkbox">', 'input');
    box.focus();
    expect(isTypingElsewhere(own)).toBe(false);
  });

  it('another textarea (an agent chat prompt) is typing', () => {
    const own = mount<HTMLTextAreaElement>('<textarea class="cmd"></textarea>', '.cmd');
    const chat = mount<HTMLTextAreaElement>('<textarea class="chat"></textarea>', '.chat');
    chat.focus();
    expect(isTypingElsewhere(own)).toBe(true);
  });
});

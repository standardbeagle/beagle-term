// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import { matchPanelKey, confirmQuestion, pickOptionN, moveOption, optionsIn, isTextField, type KeyLike } from './panel-keys';

const k = (key: string, more: Partial<KeyLike> = {}): KeyLike => ({ key, ...more });
const Q = { kind: 'question' as const };
const U = { kind: 'update' as const, dismissible: true };

describe('matchPanelKey', () => {
  it('number keys pick an option on a question, and nothing on a notice', () => {
    expect(matchPanelKey(k('3'), Q)).toEqual({ type: 'pick', n: 3 });
    expect(matchPanelKey(k('0'), Q)).toBeNull();
    expect(matchPanelKey(k('3'), U)).toBeNull();
  });

  it('Esc never answers a question: it closes', () => {
    expect(matchPanelKey(k('Escape'), Q)).toEqual({ type: 'close' });
    expect(matchPanelKey(k('Escape'), { ...Q, inText: true })).toEqual({ type: 'close' });
  });

  it('Esc closes a panel as its × does, never dismissing; only a list dismisses a row with it; D / Delete dismiss', () => {
    expect(matchPanelKey(k('Escape'), U)).toEqual({ type: 'close' });
    expect(matchPanelKey(k('Escape'), { ...U, escDismisses: true })).toEqual({ type: 'dismiss' });
    expect(matchPanelKey(k('Escape'), { kind: 'update' })).toEqual({ type: 'close' });
    expect(matchPanelKey(k('d'), U)).toEqual({ type: 'dismiss' });
    expect(matchPanelKey(k('Delete'), U)).toEqual({ type: 'dismiss' });
    expect(matchPanelKey(k('d'), { kind: 'update' })).toBeNull();
    expect(matchPanelKey(k('d'), { ...Q, dismissible: true })).toBeNull();
  });

  it('S skips a question; Alt+S skips from an answer box too, by code', () => {
    expect(matchPanelKey(k('s'), Q)).toEqual({ type: 'skip' });
    expect(matchPanelKey(k('S', { shiftKey: true }), Q)).toBeNull(); // Shift+S is not S
    expect(matchPanelKey(k('s'), { ...Q, inText: true })).toBeNull();
    expect(matchPanelKey(k('ß', { altKey: true, code: 'KeyS' }), { ...Q, inText: true })).toEqual({ type: 'skip' });
    expect(matchPanelKey(k('s'), U)).toBeNull();
  });

  it('J/K and the arrows move between panels; on an option the arrows move between options', () => {
    expect(matchPanelKey(k('j'), Q)).toEqual({ type: 'next' });
    expect(matchPanelKey(k('k'), U)).toEqual({ type: 'prev' });
    expect(matchPanelKey(k('ArrowDown'), Q)).toEqual({ type: 'next' });
    expect(matchPanelKey(k('ArrowLeft'), Q)).toEqual({ type: 'prev' });
    expect(matchPanelKey(k('ArrowDown'), { ...Q, onOption: true })).toEqual({ type: 'option-next' });
    expect(matchPanelKey(k('ArrowUp'), { ...Q, onOption: true })).toEqual({ type: 'option-prev' });
    expect(matchPanelKey(k('Home'), Q)).toEqual({ type: 'first' });
    expect(matchPanelKey(k('End'), U)).toEqual({ type: 'last' });
  });

  it('in a text field letters are letters; Enter sends, Shift+Enter is a newline', () => {
    const text = { ...Q, inText: true };
    expect(matchPanelKey(k('j'), text)).toBeNull();
    expect(matchPanelKey(k('1'), text)).toBeNull();
    expect(matchPanelKey(k('ArrowDown'), text)).toBeNull();
    expect(matchPanelKey(k('Enter'), text)).toEqual({ type: 'submit-text' });
    expect(matchPanelKey(k('Enter', { shiftKey: true }), text)).toBeNull();
  });

  it('Enter confirms; R marks a notice read; ? is help', () => {
    expect(matchPanelKey(k('Enter'), Q)).toEqual({ type: 'confirm' });
    expect(matchPanelKey(k('Enter'), U)).toEqual({ type: 'confirm' });
    expect(matchPanelKey(k('r'), U)).toEqual({ type: 'mark-read' });
    expect(matchPanelKey(k('r'), Q)).toBeNull();
    expect(matchPanelKey(k('?', { shiftKey: true }), Q)).toEqual({ type: 'help' });
  });

  it('leaves Ctrl, Meta and composition alone', () => {
    expect(matchPanelKey(k('j', { ctrlKey: true }), Q)).toBeNull();
    expect(matchPanelKey(k('1', { metaKey: true }), Q)).toBeNull();
    expect(matchPanelKey(k('Enter', { isComposing: true }), Q)).toBeNull();
  });
});

describe('the DOM side', () => {
  function question(recommended = 'b', multiple = false) {
    const root = document.createElement('div');
    const role = multiple ? 'group' : 'radiogroup';
    root.innerHTML = `<div role="${role}" class="opts">
      ${['a', 'b', 'c'].map((id) => `<button type="button" data-option="${id}" aria-pressed="false">${id}${id === recommended ? '<span class="rec">rec</span>' : ''}</button>`).join('')}
    </div><textarea></textarea><button type="button" class="send" disabled>Send</button>`;
    const send = root.querySelector<HTMLButtonElement>('.send')!;
    for (const b of optionsIn(root)) {
      b.addEventListener('click', () => {
        if (!multiple) for (const o of optionsIn(root)) o.setAttribute('aria-pressed', 'false');
        b.setAttribute('aria-pressed', String(!(multiple && b.getAttribute('aria-pressed') === 'true')));
        send.disabled = false;
      });
    }
    let sent = 0;
    send.addEventListener('click', () => sent++);
    document.body.append(root);
    return { root, send, sent: () => sent };
  }

  it('pickOptionN chooses and focuses option N', () => {
    const { root } = question();
    expect(pickOptionN(root, 2, false)).toBe(true);
    const b = optionsIn(root)[1];
    expect(b.getAttribute('aria-pressed')).toBe('true');
    expect(document.activeElement).toBe(b);
    expect(pickOptionN(root, 9, false)).toBe(false);
  });

  it('Enter with nothing chosen takes the recommended option and sends', () => {
    const { root, send, sent } = question('c');
    expect(confirmQuestion(root, null, send, { multiple: false, recommended: optionsIn(root).find((o) => o.querySelector('.rec')) })).toBe(true);
    expect(optionsIn(root)[2].getAttribute('aria-pressed')).toBe('true');
    expect(sent()).toBe(1);
  });

  it('Enter on a focused option chooses it and sends', () => {
    const { root, send, sent } = question('c');
    const a = optionsIn(root)[0];
    expect(confirmQuestion(root, a, send, { multiple: false, recommended: optionsIn(root)[2] })).toBe(true);
    expect(a.getAttribute('aria-pressed')).toBe('true');
    expect(optionsIn(root)[2].getAttribute('aria-pressed')).toBe('false');
    expect(sent()).toBe(1);
  });

  it('multi-select: Enter on a focused option submits without toggling it', () => {
    const { root, send, sent } = question('', true);
    const a = optionsIn(root)[0];
    a.click(); // Space toggled it
    expect(confirmQuestion(root, a, send, { multiple: true })).toBe(true);
    expect(a.getAttribute('aria-pressed')).toBe('true');
    expect(sent()).toBe(1);
  });

  it('nothing to send: Enter does not send', () => {
    const { root, send, sent } = question('');
    expect(confirmQuestion(root, null, send, { multiple: false, recommended: null })).toBe(false);
    expect(sent()).toBe(0);
  });

  it('moveOption walks the options, wrapping', () => {
    const { root } = question();
    const [a, , c] = optionsIn(root);
    moveOption(root, a, -1);
    expect(document.activeElement).toBe(c);
    moveOption(root, c, 1);
    expect(document.activeElement).toBe(a);
  });

  it('isTextField: text boxes, not buttons or checkboxes', () => {
    const ta = document.createElement('textarea');
    const cb = document.createElement('input');
    cb.type = 'checkbox';
    expect(isTextField(ta)).toBe(true);
    expect(isTextField(cb)).toBe(false);
    expect(isTextField(document.createElement('button'))).toBe(false);
  });
});

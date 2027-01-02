/**
 * Where typed-ahead keys go when their target lands. The command input and a chat composer are
 * plain text fields and need none; a terminal registers one, because xterm turns keys into program
 * input itself and a synthetic key event would not reach the program. `paste`: the text was pasted,
 * and the program is told so the way the terminal tells it (bracketed paste, line breaks).
 */
export type TypeSink = (data: string, paste?: boolean) => void;

/** What a key types, as a {@link TypeSink} takes it: text, `\r` for Enter, `\x7f` for Backspace. Null for any other key. */
export function typedData(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'altKey' | 'metaKey'> & { isComposing?: boolean }): string | null {
  if (event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return null;
  if (event.key === 'Enter') return '\r';
  if (event.key === 'Backspace') return '\x7f';
  return event.key.length === 1 ? event.key : null;
}

/** Something typed or pasted while focus was nowhere, in the order it came. */
export interface HeldInput {
  data: string;
  paste: boolean;
}

/** Puts what was typed or pasted ahead into the element that took the keyboard (center-focus.svelte.ts). */
export function createCenterTyping() {
  const sinks = new Map<Element, TypeSink>();

  function sinkFor(target: Element): TypeSink | null {
    for (let el: Element | null = target; el; el = el.parentElement) {
      const sink = sinks.get(el);
      if (sink) return sink;
    }
    return null;
  }

  /** Put held input into the element that took focus, in order: runs of keys together, each paste as one. */
  function replayHeld(target: HTMLElement, held: readonly HeldInput[]): void {
    let keys = '';
    const flushKeys = () => {
      if (keys) replay(target, keys);
      keys = '';
    };
    for (const item of held) {
      if (!item.paste) {
        keys += item.data;
        continue;
      }
      flushKeys();
      const sink = sinkFor(target);
      // A field takes a paste as text: its line breaks are not Enter presses.
      if (sink) sink(item.data, true);
      else insertText(target, item.data.replace(/\r\n?/g, '\n'));
    }
    flushKeys();
  }

  /** Type `data` (text, `\r` for Enter, `\x7f` for Backspace) into the element that took focus. */
  function replay(target: HTMLElement, data: string): void {
    const sink = sinkFor(target);
    if (sink) {
      sink(data);
      return;
    }
    const doc = target.ownerDocument;
    let text = '';
    const flushText = () => {
      if (!text) return;
      insertText(target, text);
      text = '';
    };
    for (const ch of data) {
      if (ch === '\r') {
        flushText();
        target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true, cancelable: true }));
      } else if (ch === '\x7f') {
        flushText();
        if (target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement) {
          const before = target.value;
          if (!doc.execCommand?.('delete') || target.value === before) {
            target.value = before.slice(0, -1);
            target.dispatchEvent(new Event('input', { bubbles: true }));
          }
        } else {
          doc.execCommand?.('delete');
        }
      } else {
        text += ch;
      }
    }
    flushText();
  }

  function insertText(target: HTMLElement, text: string): void {
    const doc = target.ownerDocument;
    // The browser's own insertion keeps the caret, the undo stack and the input event a bound
    // value listens for; a plain field assignment is the fallback where that is unavailable.
    const field = target instanceof HTMLTextAreaElement || target instanceof HTMLInputElement ? target : null;
    const before = field?.value;
    const inserted = doc.execCommand?.('insertText', false, text) === true;
    if (inserted && (!field || field.value !== before)) return;
    if (field) {
      const start = field.selectionStart ?? field.value.length;
      const end = field.selectionEnd ?? field.value.length;
      field.value = field.value.slice(0, start) + text + field.value.slice(end);
      field.selectionStart = field.selectionEnd = start + text.length;
      field.dispatchEvent(new Event('input', { bubbles: true }));
    }
  }

  return {
    replay,
    replayHeld,
    hasSink: (target: Element): boolean => sinkFor(target) !== null,
    /** `el` types held keys into its program through `sink`; returns the unregister. */
    register(el: Element, sink: TypeSink): () => void {
      sinks.set(el, sink);
      return () => { if (sinks.get(el) === sink) sinks.delete(el); };
    }
  };
}

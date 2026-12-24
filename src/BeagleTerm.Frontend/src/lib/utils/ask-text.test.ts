import { describe, expect, it } from 'vitest';
import { askText } from './ask-text';

describe('askText', () => {
  it('words a program dialog as a dialog, not as a question the agent asked', () => {
    expect(askText('dialog open')).toBe('A dialog is open in this terminal');
    expect(askText('Dialog open · also 1 run queued')).toBe('A dialog is open in this terminal · also 1 run queued');
  });

  it('leaves what is really asked as it was said', () => {
    expect(askText('Trust this folder?')).toBe('Trust this folder?');
    expect(askText('Close the dialog open in the editor?')).toBe('Close the dialog open in the editor?');
  });

  it('knows nothing when the daemon only says that something waits', () => {
    expect(askText('a question')).toBeNull();
    expect(askText('a question · also 1 run queued')).toBe('It is waiting for you in its terminal · also 1 run queued');
    expect(askText(null)).toBeNull();
  });
});

import { describe, it, expect } from 'vitest';
import {
  extractPromptData,
  canSubmit,
  buildInputPayload,
  getDisplayPrompt,
  isDefaultPrompt,
} from './stdin-prompt';

describe('extractPromptData', () => {
  it('extracts all fields from complete data', () => {
    const data = {
      processId: 'pty-session-123',
      promptText: 'Enter your name:',
    };
    const result = extractPromptData(data);
    expect(result).toEqual({
      processId: 'pty-session-123',
      promptText: 'Enter your name:',
    });
  });

  it('defaults processId to empty string when missing', () => {
    const data = { promptText: 'Continue?' };
    const result = extractPromptData(data);
    expect(result.processId).toBe('');
    expect(result.promptText).toBe('Continue?');
  });

  it('defaults promptText when missing', () => {
    const data = { processId: 'session-abc' };
    const result = extractPromptData(data);
    expect(result.processId).toBe('session-abc');
    expect(result.promptText).toBe('Waiting for input');
  });

  it('defaults both fields when data is empty', () => {
    const result = extractPromptData({});
    expect(result).toEqual({
      processId: '',
      promptText: 'Waiting for input',
    });
  });

  it('handles null values correctly', () => {
    const data = {
      processId: null as unknown as string,
      promptText: null as unknown as string,
    };
    const result = extractPromptData(data);
    expect(result.processId).toBe('');
    expect(result.promptText).toBe('Waiting for input');
  });

  it('handles undefined values correctly', () => {
    const data = {
      processId: undefined as unknown as string,
      promptText: undefined as unknown as string,
    };
    const result = extractPromptData(data);
    expect(result.processId).toBe('');
    expect(result.promptText).toBe('Waiting for input');
  });

  it('defaults empty string promptText', () => {
    const data = { processId: 'session-123', promptText: '' };
    const result = extractPromptData(data);
    expect(result.promptText).toBe('Waiting for input');
  });
});

describe('canSubmit', () => {
  it('returns true when both processId and inputValue are provided', () => {
    expect(canSubmit('session-123', 'yes')).toBe(true);
  });

  it('returns false when processId is empty', () => {
    expect(canSubmit('', 'yes')).toBe(false);
  });

  it('returns false when inputValue is empty', () => {
    expect(canSubmit('session-123', '')).toBe(false);
  });

  it('returns false when both are empty', () => {
    expect(canSubmit('', '')).toBe(false);
  });

  it('returns true for whitespace-only inputValue', () => {
    expect(canSubmit('session-123', '   ')).toBe(true);
  });

  it('handles single character input', () => {
    expect(canSubmit('session-123', 'y')).toBe(true);
  });

  it('returns false for null-like processId', () => {
    expect(canSubmit('' as string, 'input')).toBe(false);
  });
});

describe('buildInputPayload', () => {
  it('builds payload with sessionId and input suffixed with newline', () => {
    const result = buildInputPayload('session-123', 'hello');
    expect(result).toEqual({
      sessionId: 'session-123',
      input: 'hello\n',
    });
  });

  it('preserves existing newlines in input', () => {
    const result = buildInputPayload('session-123', 'line1\nline2');
    expect(result).toEqual({
      sessionId: 'session-123',
      input: 'line1\nline2\n',
    });
  });

  it('handles empty string input', () => {
    const result = buildInputPayload('session-123', '');
    expect(result).toEqual({
      sessionId: 'session-123',
      input: '\n',
    });
  });

  it('handles special characters in input', () => {
    const result = buildInputPayload('session-123', '!@#$%^&*()');
    expect(result.input).toBe('!@#$%^&*()\n');
  });

  it('handles unicode input', () => {
    const result = buildInputPayload('session-123', 'Hello 世界');
    expect(result.input).toBe('Hello 世界\n');
  });

  it('handles input with tabs', () => {
    const result = buildInputPayload('session-123', 'col1\tcol2');
    expect(result.input).toBe('col1\tcol2\n');
  });
});

describe('getDisplayPrompt', () => {
  it('returns the input when non-empty', () => {
    expect(getDisplayPrompt('Enter value:')).toBe('Enter value:');
  });

  it('returns default for empty string', () => {
    expect(getDisplayPrompt('')).toBe('Waiting for input');
  });

  it('returns default for whitespace-only string', () => {
    expect(getDisplayPrompt('   ')).toBe('Waiting for input');
  });

  it('preserves leading/trailing whitespace in non-empty prompts', () => {
    expect(getDisplayPrompt('  Enter:  ')).toBe('Enter:');
  });

  it('preserves multi-line prompts', () => {
    const multiLine = 'Line 1\nLine 2';
    expect(getDisplayPrompt(multiLine)).toBe(multiLine);
  });
});

describe('isDefaultPrompt', () => {
  it('returns true for default prompt text', () => {
    expect(isDefaultPrompt('Waiting for input')).toBe(true);
  });

  it('returns false for custom prompt', () => {
    expect(isDefaultPrompt('Continue?')).toBe(false);
  });

  it('returns false for empty string', () => {
    expect(isDefaultPrompt('')).toBe(false);
  });

  it('is case-sensitive', () => {
    expect(isDefaultPrompt('waiting for input')).toBe(false);
    expect(isDefaultPrompt('WAITING FOR INPUT')).toBe(false);
  });

  it('returns false for similar but different prompts', () => {
    expect(isDefaultPrompt('Waiting for input:')).toBe(false);
    expect(isDefaultPrompt('Waiting for inputs')).toBe(false);
  });
});

describe('stdin prompt workflow integration', () => {
  it('handles complete submission flow', () => {
    const data = {
      processId: 'pty-session-abc',
      promptText: 'Continue? [y/N]',
    };

    const promptData = extractPromptData(data);
    expect(promptData.processId).toBe('pty-session-abc');
    expect(promptData.promptText).toBe('Continue? [y/N]');

    expect(isDefaultPrompt(promptData.promptText)).toBe(false);
    expect(getDisplayPrompt(promptData.promptText)).toBe('Continue? [y/N]');

    const inputValue = 'y';
    expect(canSubmit(promptData.processId, inputValue)).toBe(true);

    const payload = buildInputPayload(promptData.processId, inputValue);
    expect(payload.sessionId).toBe('pty-session-abc');
    expect(payload.input).toBe('y\n');
  });

  it('handles empty data with defaults', () => {
    const promptData = extractPromptData({});
    expect(promptData.processId).toBe('');
    expect(promptData.promptText).toBe('Waiting for input');

    expect(isDefaultPrompt(promptData.promptText)).toBe(true);
    expect(canSubmit(promptData.processId, 'input')).toBe(false);
  });

  it('handles submission with whitespace input', () => {
    const data = { processId: 'session-xyz', promptText: '' };
    const promptData = extractPromptData(data);

    const inputValue = '   ';
    expect(canSubmit(promptData.processId, inputValue)).toBe(true);

    const payload = buildInputPayload(promptData.processId, inputValue);
    expect(payload.input).toBe('   \n');
  });

  it('handles prompt text edge cases', () => {
    const emptyPrompt = extractPromptData({ processId: 's1', promptText: '' });
    expect(isDefaultPrompt(emptyPrompt.promptText)).toBe(true);
    expect(getDisplayPrompt(emptyPrompt.promptText)).toBe('Waiting for input');

    const whitespacePrompt = extractPromptData({ processId: 's2', promptText: '   ' });
    // Whitespace-only is stored as-is in extracted data
    expect(isDefaultPrompt(whitespacePrompt.promptText)).toBe(false);
    // But getDisplayPrompt normalizes it to default
    expect(getDisplayPrompt(whitespacePrompt.promptText)).toBe('Waiting for input');
  });

  it('validates before payload construction', () => {
    const data = { processId: '', promptText: 'Enter name:' };
    const promptData = extractPromptData(data);

    const inputValue = 'Alice';
    expect(canSubmit(promptData.processId, inputValue)).toBe(false);

    promptData.processId = 'session-fixed';
    expect(canSubmit(promptData.processId, inputValue)).toBe(true);

    const payload = buildInputPayload(promptData.processId, inputValue);
    expect(payload.sessionId).toBe('session-fixed');
    expect(payload.input).toBe('Alice\n');
  });
});

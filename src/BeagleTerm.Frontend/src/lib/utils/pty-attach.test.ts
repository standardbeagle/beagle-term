import { describe, it, expect } from 'vitest';
import { classifyAttachError } from './pty-attach';

const attach = { processId: 'process:1', correlationId: 'c-1' };

describe('classifyAttachError', () => {
  it('not-found for the process is proof it is gone, whoever asked', () => {
    expect(classifyAttachError({ processId: 'process:1', code: 'not-found' }, attach)).toBe('gone');
    expect(classifyAttachError({ correlationId: 'c-1', code: 'not-found' }, attach)).toBe('gone');
  });

  it('any other refusal of THIS attach is a failure, not a verdict', () => {
    expect(classifyAttachError({ correlationId: 'c-1', processId: 'process:1' }, attach)).toBe('failed');
  });

  it('ignores another attach\'s refusal and another process\'s not-found', () => {
    expect(classifyAttachError({ correlationId: 'c-2', processId: 'process:1' }, attach)).toBe('ignore');
    expect(classifyAttachError({ processId: 'process:2', code: 'not-found' }, attach)).toBe('ignore');
    expect(classifyAttachError({ processId: 'process:1' }, { processId: 'process:1', correlationId: null }))
      .toBe('ignore');
  });

  it('held-elsewhere is the process store\'s to report', () => {
    expect(classifyAttachError({ correlationId: 'c-1', code: 'held-elsewhere' }, attach)).toBe('ignore');
  });
});

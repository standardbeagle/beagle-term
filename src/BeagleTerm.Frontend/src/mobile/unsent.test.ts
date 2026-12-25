import { describe, it, expect } from 'vitest';
import { unsent } from './unsent';

describe('unsent', () => {
  it('takes out what was sent and keeps what was written since', () => {
    expect(unsent('run the tests', 'run the tests')).toBe('');
    expect(unsent('run the tests and lint', 'run the tests')).toBe('and lint');
    expect(unsent('something else', 'run the tests')).toBe('something else');
    expect(unsent('', 'run the tests')).toBe('');
    expect(unsent('run the tests', 'run the test')).toBe('run the tests');
  });
});

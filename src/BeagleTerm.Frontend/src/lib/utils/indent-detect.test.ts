import { describe, expect, it } from 'vitest';
import { detectIndent } from './indent-detect';

describe('detectIndent', () => {
  it('reads four spaces from a Python file, nested blocks included', () => {
    expect(detectIndent('def a(x):\n    if x:\n        return 1\n\n    return 0\n')).toBe('    ');
  });
  it('reads two spaces', () => {
    expect(detectIndent('a {\n  b {\n    c\n  }\n}\n')).toBe('  ');
  });
  it('reads tabs', () => {
    expect(detectIndent('func a() {\n\treturn\n}\n')).toBe('\t');
  });
  it('is not misled by one aligned line', () => {
    expect(detectIndent('a:\n  b\nc:\n  d\ne(f,\n  g)\nlong(\n     h)\n')).toBe('  ');
  });
  it('knows nothing of a file without indentation', () => {
    expect(detectIndent('one\ntwo\r\n')).toBeNull();
    expect(detectIndent('')).toBeNull();
  });
});

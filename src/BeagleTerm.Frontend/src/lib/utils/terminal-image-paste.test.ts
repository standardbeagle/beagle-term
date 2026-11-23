import { describe, expect, it } from 'vitest';
import { fileToBase64, pastedImage, pathForPaste, type ClipboardLike } from './terminal-image-paste';

function clipboard(text: string, items: { kind: string; type: string; file?: File | null }[]): ClipboardLike {
  return {
    items: items.map((i) => ({ kind: i.kind, type: i.type, getAsFile: () => i.file ?? null })),
    getData: (format) => (format === 'text/plain' ? text : '')
  };
}

const png = new File([new Uint8Array([137, 80, 78, 71])], 'image.png', { type: 'image/png' });

describe('pastedImage', () => {
  it('takes a screenshot: an image and no text', () => {
    expect(pastedImage(clipboard('', [{ kind: 'file', type: 'image/png', file: png }]))).toBe(png);
  });

  it('leaves a paste with text to xterm, even beside an image (a picture copied out of a page)', () => {
    expect(pastedImage(clipboard('https://example.com/cat.png', [{ kind: 'file', type: 'image/png', file: png }]))).toBeNull();
  });

  it('ignores image types the host will not store', () => {
    const svg = new File(['<svg/>'], 'a.svg', { type: 'image/svg+xml' });
    expect(pastedImage(clipboard('', [{ kind: 'file', type: 'image/svg+xml', file: svg }]))).toBeNull();
  });

  it('ignores a non-file item and a clipboard with nothing', () => {
    expect(pastedImage(clipboard('', [{ kind: 'string', type: 'image/png' }]))).toBeNull();
    expect(pastedImage(clipboard('', []))).toBeNull();
    expect(pastedImage(null)).toBeNull();
  });
});

describe('pathForPaste', () => {
  it('pastes a one-word path bare', () => {
    expect(pathForPaste('/home/me/.config/beagleterm/pasted-images/paste-1.png')).toBe('/home/me/.config/beagleterm/pasted-images/paste-1.png');
  });

  it('quotes a path with a space so the program reads one argument', () => {
    expect(pathForPaste('C:\\Users\\Jo Smith\\paste-1.png')).toBe('"C:\\Users\\Jo Smith\\paste-1.png"');
  });
});

describe('fileToBase64', () => {
  it('encodes the bytes with no data: prefix', async () => {
    expect(await fileToBase64(png)).toBe(btoa(String.fromCharCode(137, 80, 78, 71)));
  });
});

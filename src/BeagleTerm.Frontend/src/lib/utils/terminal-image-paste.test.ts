import { describe, expect, it } from 'vitest';
import { filesBesideText, pastedFiles, type ClipboardLike } from './terminal-image-paste';

function clipboard(text: string, items: { kind: string; type: string; file?: File | null }[]): ClipboardLike {
  return {
    items: items.map((i) => ({ kind: i.kind, type: i.type, getAsFile: () => i.file ?? null })),
    getData: (format) => (format === 'text/plain' ? text : '')
  };
}

const png = new File([new Uint8Array([137, 80, 78, 71])], 'image.png', { type: 'image/png' });
const pdf = new File([new Uint8Array([37, 80, 68, 70])], 'report.pdf', { type: 'application/pdf' });

describe('pastedFiles', () => {
  it('takes a screenshot: an image and no text', () => {
    expect(pastedFiles(clipboard('', [{ kind: 'file', type: 'image/png', file: png }]))).toEqual([png]);
  });

  it('takes any file, not only images (a file copied in the file manager)', () => {
    expect(pastedFiles(clipboard('', [
      { kind: 'file', type: 'application/pdf', file: pdf },
      { kind: 'file', type: 'image/png', file: png }
    ]))).toEqual([pdf, png]);
  });

  it('leaves a paste with text to xterm, even beside a file (a picture copied out of a page)', () => {
    expect(pastedFiles(clipboard('https://example.com/cat.png', [{ kind: 'file', type: 'image/png', file: png }]))).toEqual([]);
  });

  it('ignores a non-file item and a clipboard with nothing', () => {
    expect(pastedFiles(clipboard('', [{ kind: 'string', type: 'image/png' }]))).toEqual([]);
    expect(pastedFiles(clipboard('', []))).toEqual([]);
    expect(pastedFiles(null)).toEqual([]);
  });
});

describe('filesBesideText', () => {
  it('names the files a paste of text leaves behind, and none when the paste takes them', () => {
    expect(filesBesideText(clipboard('words', [{ kind: 'file', type: 'image/png', file: png }]))).toEqual([png]);
    expect(filesBesideText(clipboard('', [{ kind: 'file', type: 'image/png', file: png }]))).toEqual([]);
    expect(filesBesideText(clipboard('words', []))).toEqual([]);
  });
});

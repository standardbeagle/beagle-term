import { describe, it, expect } from 'vitest';
import { appendDictated, dictationError, recognitionCtor, startDictation, type RecognitionLike } from './speech';

class FakeRecognition implements RecognitionLike {
  static last: FakeRecognition | null = null;
  lang = '';
  interimResults = false;
  continuous = true;
  onresult: RecognitionLike['onresult'] = null;
  onerror: RecognitionLike['onerror'] = null;
  onend: RecognitionLike['onend'] = null;
  started = false;
  constructor() {
    FakeRecognition.last = this;
  }
  start() {
    this.started = true;
  }
  stop() {
    this.onend?.();
  }
}

const result = (transcript: string, isFinal: boolean) => ({ isFinal, 0: { transcript } });

describe('dictating a reply', () => {
  it('is offered only where the browser has a recognizer', () => {
    expect(recognitionCtor({})).toBeNull();
    expect(recognitionCtor({ webkitSpeechRecognition: FakeRecognition })).toBe(FakeRecognition);
    expect(startDictation({ onText: () => {}, onEnd: () => {} }, null)).toBeNull();
  });

  it('reports settled and still-changing words, and ends with a reason only for a real failure', () => {
    const texts: Array<[string, string]> = [];
    const ends: Array<string | null> = [];
    const d = startDictation({ onText: (f, i) => texts.push([f, i]), onEnd: (e) => ends.push(e) }, FakeRecognition, 'en-GB')!;
    const rec = FakeRecognition.last!;
    expect(rec.started).toBe(true);
    expect(rec.interimResults).toBe(true);
    expect(rec.lang).toBe('en-GB');
    rec.onresult!({ resultIndex: 0, results: [result('run the', false)] });
    rec.onresult!({ resultIndex: 0, results: [result('run the tests', true)] });
    expect(texts).toEqual([['', 'run the'], ['run the tests', '']]);
    d.stop();
    expect(ends).toEqual([null]);

    startDictation({ onText: () => {}, onEnd: (e) => ends.push(e) }, FakeRecognition);
    FakeRecognition.last!.onerror!({ error: 'not-allowed' });
    FakeRecognition.last!.onend!();
    expect(ends[1]).toMatch(/microphone is not allowed/);
  });

  it('appends to what was typed, one space between', () => {
    expect(appendDictated('', 'yes')).toBe('yes');
    expect(appendDictated('please', 'continue')).toBe('please continue');
    expect(appendDictated('please ', 'continue')).toBe('please continue');
    expect(appendDictated('keep', '')).toBe('keep');
    expect(dictationError('no-speech')).toBeNull();
  });
});

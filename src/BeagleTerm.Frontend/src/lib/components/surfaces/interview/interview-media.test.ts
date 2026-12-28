import { describe, it, expect, vi } from 'vitest';

vi.mock('./sketch-render', () => ({
  renderSketchPng: vi.fn(async () => ({ blob: new Blob([new Uint8Array([0x89, 0x50, 0x4e, 0x47, 1, 2, 3])], { type: 'image/png' }), width: 800, height: 500 })),
  paint: vi.fn()
}));

import { attachMedia, blobBase64, chunks, MAX_AUDIO_BYTES, needsMedia, recordingType, upload, UPLOAD_CHUNK } from './interview-media';
import { readInterview, type Draft } from './interview-model';

const noSleep = async () => {};

describe('upload', () => {
  it('sends numbered parts of at most one chunk each, under one id', async () => {
    const act = vi.fn(async (..._a: unknown[]) => null as string | null);
    const data = 'A'.repeat(UPLOAD_CHUNK * 2 + 5);
    const sent = await upload(act, 3, 'audio', 'audio/webm', data, { sleep: noSleep });
    expect('id' in sent && sent.id).toMatch(/^u[0-9a-f]{16}$/);
    expect(act).toHaveBeenCalledTimes(3);
    const parts = act.mock.calls.map((c) => c[1] as Record<string, unknown>);
    expect(parts.map((p) => [p.part, p.parts, (p.data as string).length])).toEqual([[0, 3, UPLOAD_CHUNK], [1, 3, UPLOAD_CHUNK], [2, 3, 5]]);
    expect(parts.every((p) => p.round === 3 && p.kind === 'audio' && p.upload === (sent as { id: string }).id)).toBe(true);
    expect(act.mock.calls[0][0]).toBe('upload');
  });

  it('waits out a full queue, but not any other refusal', async () => {
    const act = vi.fn(async (..._a: unknown[]) => null as string | null)
      .mockResolvedValueOnce('The emitter is not taking events')
      .mockResolvedValueOnce('The terminal that asked is not taking answers right now');
    expect(await upload(act, 1, 'sketch', 'image/png', 'AAAA', { sleep: noSleep })).toHaveProperty('id');
    expect(act).toHaveBeenCalledTimes(3);
    const refuse = vi.fn(async (..._a: unknown[]) => 'The surface is gone' as string | null);
    expect(await upload(refuse, 1, 'sketch', 'image/png', 'AAAA', { sleep: noSleep })).toEqual({ error: 'The surface is gone' });
    const forever = vi.fn(async (..._a: unknown[]) => 'The emitter is not taking events' as string | null);
    expect(await upload(forever, 1, 'sketch', 'image/png', 'AAAA', { sleep: noSleep, patienceMs: 1000 })).toHaveProperty('error');
  });
});

describe('attachMedia', () => {
  const { questions } = readInterview({ questions: [
    { id: 'draw', title: 'Draw', kind: 'sketch' }, { id: 'later', title: 'Later', kind: 'sketch' }, { id: 't', title: 'T', kind: 'text' }
  ] });

  it('uploads the drawing and the recording, then names them in the answer', async () => {
    const act = vi.fn(async (..._a: unknown[]) => null as string | null);
    const drafts: Record<string, Draft> = {
      draw: { strokes: [{ color: '#000', width: 3, pts: [1, 1, 2, 2] }], audio: { blob: new Blob([new Uint8Array([0x1a, 0x45, 0xdf, 0xa3])]), mime: 'audio/webm;codecs=opus', seconds: 4.26 } },
      later: { strokes: [{ color: '#000', width: 3, pts: [1, 1] }] },
      t: { text: 'x' }
    };
    expect(needsMedia(questions, drafts)).toBe(true);
    const answers: Record<string, Record<string, unknown>> = { draw: { seconds: 2 }, later: { skipped: true }, t: { text: 'x' } };
    expect(await attachMedia(questions, drafts, answers, 1, act, { sleep: noSleep })).toBeNull();
    expect(answers.draw).toMatchObject({
      sketch: { upload: expect.stringMatching(/^u/), bytes: 7, width: 800, height: 500 },
      audio: { upload: expect.stringMatching(/^u/), bytes: 4, mime: 'audio/webm;codecs=opus', seconds: 4.3 }
    });
    expect(answers.later).toEqual({ skipped: true }); // a skipped question sends nothing
    expect(act.mock.calls.map((c) => (c[1] as { kind: string }).kind)).toEqual(['sketch', 'audio']);
  });

  it('refuses a recording over the cap before sending any of it', async () => {
    const act = vi.fn(async (..._a: unknown[]) => null as string | null);
    const big = { blob: new Blob([new Uint8Array(MAX_AUDIO_BYTES + 1)]), mime: 'audio/webm', seconds: 600 };
    const answers: Record<string, Record<string, unknown>> = { draw: {} };
    expect(await attachMedia(questions.slice(0, 1), { draw: { audio: big } }, answers, 1, act)).toMatch(/too long/);
    expect(act).not.toHaveBeenCalled();
  });
});

describe('helpers', () => {
  it('base64 and chunks', async () => {
    expect(await blobBase64(new Blob(['hello']))).toBe('aGVsbG8=');
    expect(chunks('abcde', 2)).toEqual(['ab', 'cd', 'e']);
  });

  it('records in the first type bctl takes', () => {
    expect(recordingType((t) => t === 'audio/mp4')).toBe('audio/mp4');
    expect(recordingType(() => true)).toBe('audio/webm;codecs=opus');
    expect(recordingType(() => false)).toBeNull();
  });
});

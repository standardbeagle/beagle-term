/**
 * A sketch question's drawing and recording, sent to beaglectl.
 *
 * Neither fits in one surface action (the daemon caps an action's values at 16 KB), so each goes as
 * numbered `upload` actions of at most UPLOAD_CHUNK base64 characters — `{round, sid, upload, part,
 * parts, kind: "sketch" | "audio", mime, data}` — before the `answer` (or `end`) that names it:
 * `sketch: {upload, bytes, width, height}`, `audio: {upload, bytes, mime, seconds}`. beaglectl
 * reassembles them, checks every bound again, saves the files on its own host and transcribes the
 * recording there. Nothing here talks to anything but the surface.
 *
 * The owner's event queue holds 64 events; beaglectl drains it while it waits, so a part refused as
 * queue-full is sent again after a pause, for up to UPLOAD_PATIENCE_MS.
 */
import { pressId, type Draft, type InterviewQuestion } from './interview-model';
import { renderSketchPng } from './sketch-render';

export const UPLOAD_CHUNK = 12_000;
export const MAX_SKETCH_BYTES = 1 << 20;
export const MAX_AUDIO_BYTES = 2 << 20;
export const UPLOAD_PATIENCE_MS = 120_000;

/** Sends one action; resolves to the refusal's message, or null. */
export type Act = (actionId: string, values: Record<string, unknown>) => Promise<string | null>;

export const uploadId = () => 'u' + pressId();

export async function blobBase64(blob: Blob): Promise<string> {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let bin = '';
  for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(bin);
}

export function chunks(s: string, size = UPLOAD_CHUNK): string[] {
  const out: string[] = [];
  for (let i = 0; i < s.length; i += size) out.push(s.slice(i, i + size));
  return out;
}

const queueFull = (refusal: string) => /not taking events/i.test(refusal);

/** Sends `data` as one upload's parts. Null when every part was taken, else why not. */
export async function upload(
  act: Act, round: number, kind: 'sketch' | 'audio', mime: string, data: string,
  opts: { sleep?: (ms: number) => Promise<void>; patienceMs?: number; signal?: { cancelled: boolean } } = {}
): Promise<{ id: string } | { error: string }> {
  const sleep = opts.sleep ?? ((ms: number) => new Promise<void>((r) => setTimeout(r, ms)));
  const id = uploadId();
  const parts = chunks(data);
  let waited = 0;
  for (let part = 0; part < parts.length; part++) {
    let pause = 250;
    for (;;) {
      if (opts.signal?.cancelled) return { error: 'cancelled' };
      const refusal = await act('upload', { round, sid: pressId(), upload: id, part, parts: parts.length, kind, mime, data: parts[part] });
      if (!refusal) break;
      if (!queueFull(refusal) || waited >= (opts.patienceMs ?? UPLOAD_PATIENCE_MS)) return { error: refusal };
      await sleep(pause);
      waited += pause;
      pause = Math.min(pause * 2, 2000);
    }
  }
  return { id };
}

/**
 * Uploads each sketch question's drawing and recording and writes their references into `answers`
 * (in place). A question delegated or skipped sends nothing. Null on success, else what to tell the
 * user; nothing is answered then, so they can try again.
 */
export async function attachMedia(
  questions: readonly InterviewQuestion[], drafts: Record<string, Draft>, answers: Record<string, Record<string, unknown>>,
  round: number, act: Act, opts: Parameters<typeof upload>[5] = {}
): Promise<string | null> {
  for (const q of questions) {
    if (q.kind !== 'sketch') continue;
    const a = answers[q.id];
    const d = drafts[q.id];
    if (!a || !d || a.delegated || a.skipped) continue;
    if (d.strokes?.length) {
      const png = await renderSketchPng(d.strokes, MAX_SKETCH_BYTES);
      if (!png) return 'The sketch could not be made into an image small enough to send.';
      const sent = await upload(act, round, 'sketch', 'image/png', await blobBase64(png.blob), opts);
      if ('error' in sent) return `The sketch did not go: ${sent.error}`;
      a.sketch = { upload: sent.id, bytes: png.blob.size, width: png.width, height: png.height };
    }
    if (d.audio) {
      if (d.audio.blob.size > MAX_AUDIO_BYTES) return 'The recording is too long to send; record a shorter one.';
      const sent = await upload(act, round, 'audio', d.audio.mime, await blobBase64(d.audio.blob), opts);
      if ('error' in sent) return `The recording did not go: ${sent.error}`;
      a.audio = { upload: sent.id, bytes: d.audio.blob.size, mime: d.audio.mime, seconds: Math.round(d.audio.seconds * 10) / 10 };
    }
  }
  return null;
}

/** True when some answer to be sent carries a drawing or a recording, so the send must upload first. */
export function needsMedia(questions: readonly InterviewQuestion[], drafts: Record<string, Draft>): boolean {
  return questions.some((q) => q.kind === 'sketch' && !drafts[q.id]?.delegated && (!!drafts[q.id]?.strokes?.length || !!drafts[q.id]?.audio));
}

/** The first recording type this browser's MediaRecorder can make that beaglectl takes. */
export function recordingType(isSupported: (t: string) => boolean): string | null {
  for (const t of ['audio/webm;codecs=opus', 'audio/webm', 'audio/ogg;codecs=opus', 'audio/mp4']) if (isSupported(t)) return t;
  return null;
}

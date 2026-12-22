<script lang="ts">
  /**
   * sketch: draw on a canvas (pen, eraser, clear, three colours) and talk. The recording is made in
   * the window (MediaRecorder) and, with the drawing, goes to bctl as `upload` actions when the
   * answers are sent (`interview-media.ts`); bctl saves both on its host and transcribes the
   * recording there. When the microphone is refused or missing, a box takes typed words instead.
   *
   * The strokes and the recording live in the draft (interviewState), so a desktop switch keeps
   * them; a recording in progress is stopped and kept when the card goes.
   */
  import { onMount } from 'svelte';
  import {
    MAX_SKETCH_POINTS, SKETCH_H, SKETCH_W, sketchPoints, type Draft, type InterviewQuestion, type Stroke
  } from '../interview-model';
  import { MAX_AUDIO_BYTES, recordingType } from '../interview-media';
  import { paint } from '../sketch-render';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const COLORS = [
    { name: 'Black', value: '#1f2328' },
    { name: 'Red', value: '#d1242f' },
    { name: 'Blue', value: '#0969da' }
  ];
  /** Long enough to explain a screen; at 32 kbit/s about 720 KB, well inside the upload cap. */
  const MAX_RECORD_SECONDS = 180;

  let canvas = $state<HTMLCanvasElement | null>(null);
  let color = $state(COLORS[0].value);
  let erasing = $state(false);
  let mic = $state<'idle' | 'asking' | 'recording' | 'denied' | 'unsupported'>('idle');
  let elapsed = $state(0);
  let audioUrl = $state<string | null>(null);
  let full = $state(false);

  const voice = $derived(question.voice !== false);
  const typed = $derived(!voice || mic === 'denied' || mic === 'unsupported');

  let live: Stroke | null = null;
  let recorder: MediaRecorder | null = null;
  let stream: MediaStream | null = null;
  let tick: ReturnType<typeof setInterval> | null = null;
  let startedAt = 0;
  let destroyed = false;

  function redraw() {
    const ctx = canvas?.getContext('2d');
    if (ctx) paint(ctx, live ? [...(draft.strokes ?? []), live] : (draft.strokes ?? []), 1);
  }

  $effect(() => {
    // Re-read the strokes deeply so an undo or a clear repaints.
    void JSON.stringify(draft.strokes);
    void canvas;
    redraw();
  });

  function point(e: PointerEvent): [number, number] {
    const r = canvas!.getBoundingClientRect();
    // A zero box (no layout yet) draws at 1:1 rather than dividing by zero.
    const sx = r.width ? SKETCH_W / r.width : 1;
    const sy = r.height ? SKETCH_H / r.height : 1;
    const x = Math.max(0, Math.min(SKETCH_W, (e.clientX - r.left) * sx));
    const y = Math.max(0, Math.min(SKETCH_H, (e.clientY - r.top) * sy));
    return [Math.round(x * 10) / 10, Math.round(y * 10) / 10];
  }

  function down(e: PointerEvent) {
    if (locked || !canvas) return;
    if (sketchPoints(draft) >= MAX_SKETCH_POINTS) {
      full = true;
      return;
    }
    e.preventDefault();
    try { canvas.setPointerCapture?.(e.pointerId); } catch { /* not every pointer can be captured */ }
    live = { color, width: erasing ? 18 : 3, ...(erasing ? { erase: true } : {}), pts: point(e) };
    redraw();
  }

  function move(e: PointerEvent) {
    if (!live) return;
    if (sketchPoints(draft) + live.pts.length / 2 >= MAX_SKETCH_POINTS) {
      full = true;
      return;
    }
    live.pts.push(...point(e));
    redraw();
  }

  function up() {
    if (!live) return;
    const s = live;
    live = null;
    draft.strokes = [...(draft.strokes ?? []), s];
    delete draft.delegated;
  }

  function undo() {
    draft.strokes = (draft.strokes ?? []).slice(0, -1);
    full = false;
  }

  function clear() {
    draft.strokes = [];
    full = false;
  }

  function stopTracks() {
    stream?.getTracks().forEach((t) => t.stop());
    stream = null;
    if (tick) clearInterval(tick);
    tick = null;
  }

  async function record() {
    if (locked || mic === 'recording' || mic === 'asking') return;
    const type = typeof MediaRecorder === 'undefined' ? null : recordingType((t) => MediaRecorder.isTypeSupported(t));
    if (!navigator.mediaDevices?.getUserMedia || !type) {
      mic = 'unsupported';
      return;
    }
    mic = 'asking';
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: true });
    } catch {
      mic = 'denied';
      return;
    }
    if (destroyed) {
      stopTracks();
      return;
    }
    const parts: Blob[] = [];
    let bytes = 0;
    recorder = new MediaRecorder(stream, { mimeType: type, audioBitsPerSecond: 32_000 });
    recorder.ondataavailable = (ev) => {
      bytes += ev.data.size;
      parts.push(ev.data);
      if (bytes > MAX_AUDIO_BYTES * 0.9) recorder?.stop(); // stop before the cap, not past it
    };
    recorder.onstop = () => {
      const seconds = (Date.now() - startedAt) / 1000;
      stopTracks();
      recorder = null;
      const blob = new Blob(parts, { type: type.split(';')[0] });
      if (blob.size) {
        draft.audio = { blob, mime: type, seconds };
        delete draft.delegated;
      }
      if (!destroyed) {
        mic = 'idle';
        setUrl(blob.size ? blob : null);
      }
    };
    startedAt = Date.now();
    elapsed = 0;
    recorder.start(1000);
    mic = 'recording';
    tick = setInterval(() => {
      if (destroyed) return;
      elapsed = Math.round((Date.now() - startedAt) / 1000);
      if (elapsed >= MAX_RECORD_SECONDS) recorder?.stop();
    }, 500);
  }

  function stop() {
    if (recorder && recorder.state !== 'inactive') recorder.stop();
  }

  function discard() {
    delete draft.audio;
    setUrl(null);
  }

  function setUrl(blob: Blob | null) {
    if (audioUrl) URL.revokeObjectURL(audioUrl);
    audioUrl = blob && typeof URL.createObjectURL === 'function' ? URL.createObjectURL(blob) : null;
  }

  onMount(() => {
    if (draft.audio) setUrl(draft.audio.blob);
    return () => {
      destroyed = true;
      // The recording so far is kept: onstop still writes it into the draft.
      if (recorder && recorder.state !== 'inactive') recorder.stop();
      else stopTracks();
      if (tick) clearInterval(tick);
      if (audioUrl) URL.revokeObjectURL(audioUrl);
    };
  });

  const mmss = (s: number) => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`;
</script>

<div class="sk">
  <div class="tools" role="toolbar" aria-label="Drawing tools">
    {#each COLORS as c (c.value)}
      <button type="button" class="swatch" style:--sw={c.value} aria-label="{c.name} pen" aria-pressed={!erasing && color === c.value}
        disabled={locked} onclick={() => { color = c.value; erasing = false; }}></button>
    {/each}
    <button type="button" class="small" aria-pressed={erasing} disabled={locked} onclick={() => (erasing = !erasing)}>Eraser</button>
    <button type="button" class="small" disabled={locked || !draft.strokes?.length} onclick={undo}>Undo</button>
    <button type="button" class="small" disabled={locked || !draft.strokes?.length} onclick={clear}>Clear</button>
    {#if full}<span class="hint">The drawing is full; undo or clear to keep drawing.</span>{/if}
  </div>
  <canvas bind:this={canvas} width={SKETCH_W} height={SKETCH_H} class:locked aria-label="Sketch: draw with the mouse, a pen or a finger"
    data-testid="sketch-canvas" onpointerdown={down} onpointermove={move} onpointerup={up} onpointercancel={up} onpointerleave={up}></canvas>

  {#if voice}
    <div class="voice" data-testid="sketch-voice">
      {#if mic === 'recording'}
        <button type="button" class="small rec" onclick={stop}>■ Stop</button>
        <span class="hint" role="status">Recording {mmss(elapsed)} of {mmss(MAX_RECORD_SECONDS)}</span>
      {:else}
        <button type="button" class="small" disabled={locked || mic === 'asking'} onclick={record}>
          ● {draft.audio ? 'Record again' : 'Record what you want to say'}
        </button>
        {#if mic === 'asking'}<span class="hint">Asking for the microphone…</span>{/if}
        {#if draft.audio}
          <span class="hint">{mmss(draft.audio.seconds)} recorded</span>
          {#if audioUrl}<audio controls src={audioUrl}></audio>{/if}
          {#if !locked}<button type="button" class="link" onclick={discard}>Discard</button>{/if}
        {/if}
      {/if}
    </div>
    <div class="hint">The recording goes to the computer the agent runs on and is transcribed there; it is never sent anywhere else.</div>
  {/if}
  {#if typed}
    {#if mic === 'denied'}<div class="hint" role="alert">The microphone was not allowed. Type what you would have said instead.</div>{/if}
    {#if mic === 'unsupported'}<div class="hint" role="alert">This window cannot record. Type what you would have said instead.</div>{/if}
    <textarea rows="3" placeholder="What should the agent know about this sketch?" aria-label="What you would say about the sketch"
      disabled={locked} value={draft.text ?? ''} oninput={(e) => { draft.text = e.currentTarget.value; delete draft.delegated; }}></textarea>
  {/if}
</div>

<style>
  .sk {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .tools,
  .voice {
    display: flex;
    gap: 6px;
    align-items: center;
    flex-wrap: wrap;
  }
  .swatch {
    width: 26px;
    height: 26px;
    border-radius: 50%;
    border: 2px solid var(--border-color);
    background: var(--sw);
    cursor: pointer;
    padding: 0;
  }
  .swatch[aria-pressed='true'] {
    outline: 2px solid var(--accent);
    outline-offset: 2px;
  }
  .small[aria-pressed='true'] {
    border-color: var(--accent);
  }
  canvas {
    width: 100%;
    max-width: 800px;
    aspect-ratio: 8 / 5;
    height: auto;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: #ffffff;
    touch-action: none;
    cursor: crosshair;
  }
  canvas.locked {
    cursor: default;
    opacity: 0.8;
  }
  .rec {
    color: var(--accent-red);
    border-color: var(--accent-red) !important;
  }
  audio {
    height: 30px;
    max-width: 260px;
  }
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
</style>

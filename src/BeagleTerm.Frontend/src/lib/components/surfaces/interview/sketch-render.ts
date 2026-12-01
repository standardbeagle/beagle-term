/**
 * Draws a sketch question's strokes, on white paper, onto a canvas. One function both the live
 * canvas and the PNG that is sent use, so what goes to the agent is what the user saw. The PNG is
 * made at the logical size (SKETCH_W x SKETCH_H), or smaller when that is over the byte cap.
 *
 * Its own module so tests can stand in for `renderSketchPng` (happy-dom has no canvas).
 */
import { SKETCH_H, SKETCH_W, type Stroke } from './interview-model';

export function paint(ctx: CanvasRenderingContext2D, strokes: readonly Stroke[], scale: number): void {
  ctx.save();
  ctx.setTransform(scale, 0, 0, scale, 0, 0);
  ctx.fillStyle = '#ffffff';
  ctx.fillRect(0, 0, SKETCH_W, SKETCH_H);
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  for (const s of strokes) {
    if (s.pts.length < 2) continue;
    ctx.strokeStyle = s.erase ? '#ffffff' : s.color;
    ctx.lineWidth = s.width;
    ctx.beginPath();
    ctx.moveTo(s.pts[0], s.pts[1]);
    if (s.pts.length === 2) ctx.lineTo(s.pts[0] + 0.1, s.pts[1] + 0.1); // a dot
    for (let i = 2; i < s.pts.length; i += 2) ctx.lineTo(s.pts[i], s.pts[i + 1]);
    ctx.stroke();
  }
  ctx.restore();
}

/** The sketch as a PNG of at most `maxBytes`, halving the size until it fits; null if it never does. */
export async function renderSketchPng(strokes: readonly Stroke[], maxBytes: number): Promise<{ blob: Blob; width: number; height: number } | null> {
  for (const scale of [1, 0.5, 0.25]) {
    const canvas = document.createElement('canvas');
    canvas.width = Math.round(SKETCH_W * scale);
    canvas.height = Math.round(SKETCH_H * scale);
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;
    paint(ctx, strokes, scale);
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, 'image/png'));
    if (blob && blob.size <= maxBytes) return { blob, width: canvas.width, height: canvas.height };
  }
  return null;
}

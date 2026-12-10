/**
 * Whether the image viewer (MediaViewer) offers zoom at all. Zoom is offered only when it would change
 * something: the picture on screen is not the picture's own pixels — fit scaled it down to the pane, or
 * scaled a small icon up — or the user is already zoomed (the controls stay until they are back at fit).
 * An image shown at 1:1 that fits gets no zoom buttons, no zoom cursor and no click-to-zoom.
 *
 * An image with no intrinsic size (an SVG with only a viewBox: naturalWidth 0) is drawn to fit and has
 * no "actual size" to toggle to, so it is not zoomable. An SVG WITH a size is judged like any image by
 * how it is shown against that size.
 */
export interface ZoomInputs {
  /** The image's own size (naturalWidth/Height); null before it loads. */
  natural: { w: number; h: number } | null;
  /** The size it is drawn at on screen right now; null before it is laid out. */
  shown: { w: number; h: number } | null;
  /** 'fit', or the user's scale factor. */
  zoom: 'fit' | number;
}

/** Sub-pixel rounding between the layout and the natural size is not a scale. */
const TOLERANCE_PX = 1;

export function isZoomable({ natural, shown, zoom }: ZoomInputs): boolean {
  if (!natural || natural.w <= 0 || natural.h <= 0) return false;
  if (zoom !== 'fit') return true;
  if (!shown) return false;
  return Math.abs(shown.w - natural.w) > TOLERANCE_PX || Math.abs(shown.h - natural.h) > TOLERANCE_PX;
}

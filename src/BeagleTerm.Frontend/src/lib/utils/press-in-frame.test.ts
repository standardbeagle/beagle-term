import { describe, it, expect } from 'vitest';
import { pressedInFrame, type FrameTimes } from './press-in-frame';

const NOW = 100_000;
const ago = (ms: number) => NOW - ms;
const pressed = (times: Partial<FrameTimes>) =>
  pressedInFrame(NOW, { pressUnsure: false, mouseCameAt: null, ownPressAt: -Infinity, otherFrameAt: -Infinity, ...times });

describe('pressedInFrame', () => {
  it.each<[string, Partial<FrameTimes>, boolean]>([
    ['nothing was pressed elsewhere (a finger, or keys in the page)', {}, true],
    ['the window had its last key long ago', { ownPressAt: ago(6000) }, true],
    ['the user types in the window', { ownPressAt: ago(100) }, false],
    ['the user types in the window while the mouse rests on the page', { ownPressAt: ago(100), mouseCameAt: ago(20_000) }, false],
    ['the user pressed Allow above the page, then moved into it', { ownPressAt: ago(900), mouseCameAt: ago(400) }, true],
    ['the user types in another frame', { otherFrameAt: ago(200) }, false],
    ['the user types in another frame while the mouse rests on the page', { otherFrameAt: ago(200), mouseCameAt: ago(20_000) }, false],
    ['the user came from another frame and pressed', { otherFrameAt: ago(200), mouseCameAt: ago(700) }, true],
    ['the press may have been a message of the app, and the mouse is elsewhere', { pressUnsure: true }, false],
    ['the press may have been a message of the app, and the mouse is on the page', { pressUnsure: true, mouseCameAt: ago(20_000) }, true],
    ['the same while the user types in the window', { pressUnsure: true, mouseCameAt: ago(20_000), ownPressAt: ago(100) }, false]
  ])('%s: %#', (_what, times, expected) => {
    expect(pressed(times)).toBe(expected);
  });
});

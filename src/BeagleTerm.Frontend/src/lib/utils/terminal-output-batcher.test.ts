import { describe, expect, it, vi } from 'vitest';
import { createTerminalOutputBatcher } from './terminal-output-batcher';

describe('createTerminalOutputBatcher', () => {
  it('coalesces output received in one animation frame', () => {
    let frame: FrameRequestCallback | undefined;
    const write = vi.fn();
    const batcher = createTerminalOutputBatcher(write, (callback) => {
      frame = callback;
      return 1;
    }, vi.fn());

    batcher.enqueue(new Uint8Array([1, 2]));
    batcher.enqueue(new Uint8Array([3, 4]));

    expect(write).not.toHaveBeenCalled();
    frame?.(0);
    expect(write).toHaveBeenCalledOnce();
    expect([...write.mock.calls[0][0]]).toEqual([1, 2, 3, 4]);
  });

  it('flushes queued output synchronously and cancels the pending frame', () => {
    const write = vi.fn();
    const cancel = vi.fn();
    const batcher = createTerminalOutputBatcher(write, vi.fn(() => 7), cancel);

    batcher.enqueue(new Uint8Array([5]));
    batcher.flush();

    expect(cancel).toHaveBeenCalledWith(7);
    expect(write).toHaveBeenCalledWith(new Uint8Array([5]));
  });

  it('drops queued output when disposed', () => {
    let frame: FrameRequestCallback | undefined;
    const write = vi.fn();
    const cancel = vi.fn();
    const batcher = createTerminalOutputBatcher(write, (callback) => {
      frame = callback;
      return 9;
    }, cancel);

    batcher.enqueue(new Uint8Array([6]));
    batcher.dispose();
    frame?.(0);

    expect(cancel).toHaveBeenCalledWith(9);
    expect(write).not.toHaveBeenCalled();
  });
});

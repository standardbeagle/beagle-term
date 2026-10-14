import { describe, it, expect } from 'vitest';
import { stopControlFor, queueStopControl, stopControlLabel } from './execution-stop';

const now = new Date();

describe('stopControlFor', () => {
  it('offers Stop on a running block, Stopping while asked, Dismiss once escalated', () => {
    expect(stopControlFor({})).toBe('stop');
    expect(stopControlFor({ stopRequested: true })).toBe('stopping');
    expect(stopControlFor({ stopRequested: true, stopEscalated: true })).toBe('dismiss');
  });

  it('offers nothing once the block has ended, however it ended', () => {
    expect(stopControlFor({ endTime: now })).toBeNull();
    expect(stopControlFor({ endTime: now, stopRequested: true, stopEscalated: true })).toBeNull();
  });
});

describe('queueStopControl', () => {
  it('is Stop while anything has not been asked to stop — one click never both asks and gives up', () => {
    expect(queueStopControl([{}, { stopRequested: true, stopEscalated: true }])).toBe('stop');
  });

  it('is Dismiss once nothing is left to ask and something escalated', () => {
    expect(queueStopControl([{ stopRequested: true }, { stopRequested: true, stopEscalated: true }])).toBe('dismiss');
  });

  it('is Stopping while every stop is still waiting on the server', () => {
    expect(queueStopControl([{ stopRequested: true }])).toBe('stopping');
  });

  it('treats an id still counted as running with no block behind it as dismissable at once', () => {
    expect(queueStopControl([], 1)).toBe('dismiss');
    expect(queueStopControl([{ stopRequested: true }], 2)).toBe('dismiss');
  });

  it('is nothing for an empty or finished queue', () => {
    expect(queueStopControl([])).toBeNull();
    expect(queueStopControl([{ endTime: now }])).toBeNull();
  });
});

describe('stopControlLabel', () => {
  it('labels the block and the queue line', () => {
    expect(stopControlLabel('stop')).toBe('Stop');
    expect(stopControlLabel('stop', true)).toBe('Stop all');
    expect(stopControlLabel('dismiss', true)).toBe('Dismiss all');
    expect(stopControlLabel('stopping', true)).toBe('Stopping…');
  });
});

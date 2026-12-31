// statewalk's side of the browser driver: driver protocol v1, JSON lines on stdin and stdout. Nothing here knows the product.
// After testwalk's kit for Node (`testwalk init models`), cut to what this driver answers.
import { createInterface } from 'node:readline';
import { setTimeout as sleep } from 'node:timers/promises';
import { inspect } from 'node:util';

/**
 * @typedef {{ id: number, op: string, protocol?: number, model?: string, adapter?: string, fixture?: string,
 *   machine?: string, action: string, instance: string, expect?: { machine: string, instance: string, from: string, to: string }[] }} Request
 * @typedef {{ state: string, fields?: Record<string, unknown> }} Seen
 */

/**
 * Reads until holds(value) and returns that value. After `limitMs` it throws, with the last value seen.
 * @template T @param {string} what @param {() => T | Promise<T>} read @param {(value: T) => boolean} holds
 * @param {number} [limitMs] @returns {Promise<T>}
 */
export async function waitUntil(what, read, holds, limitMs = 10_000) {
  const end = performance.now() + limitMs;
  for (;;) {
    const value = await read();
    if (holds(value)) return value;
    const left = end - performance.now();
    if (left <= 0) throw new Error(`waited ${limitMs / 1000} s for ${what}; last seen: ${inspect(value)}`);
    await sleep(Math.min(20, left));
  }
}

/**
 * Answers statewalk until it says bye or hangs up. An exception is answered as a fault, which is never a verdict on the product.
 * @param {{ name: string, adapters: string[], hello: (request: Request) => void, reset: (request: Request) => Promise<boolean>,
 *   perform: (request: Request) => Promise<boolean>, observe: (instance: string) => Promise<Seen> }} driver
 *   `reset` answers false when this adapter has no such fixture, `perform` when it knows no such action
 */
export async function serve({ name, adapters, hello, reset, perform, observe }) {
  /** @param {Request} request */
  async function answer(request) {
    switch (request.op) {
      case 'hello':
        if (request.protocol !== 1) throw new Error(`this driver speaks protocol 1, not ${request.protocol}`);
        hello(request);
        return { result: 'ok', driver: name, adapters, capabilities: [] };
      case 'reset':
        return await reset(request) ? { result: 'ok' } : { result: 'unsupported', message: `the adapter has no fixture '${request.fixture}'` };
      case 'perform':
        return await perform(request) ? { result: 'done' } : { result: 'unsupported', message: `no action '${request.action}'` };
      case 'observe':
        return { result: 'ok', ...await observe(request.instance) };
      case 'bye':
        return { result: 'ok' };
      default:
        throw new Error(`unknown op ${request.op}`);
    }
  }

  for await (const line of createInterface({ input: process.stdin })) {
    if (!line.trim()) continue;
    const request = JSON.parse(line);
    const reply = await answer(request).catch((fault) => {
      console.error(fault);
      return { result: 'fault', message: `${request.op}: ${fault}` };
    });
    process.stdout.write(`${JSON.stringify({ id: request.id, ...reply })}\n`);
    if (request.op === 'bye') break;
  }
}

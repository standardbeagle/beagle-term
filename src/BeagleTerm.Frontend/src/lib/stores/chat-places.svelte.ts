/**
 * Where each agent chat works (docs/design/agent-chat-improvements.md §6.3), as the daemon that runs its agent says,
 * keyed by the chat's DAEMON id — an ACP session id, or a `/claude` pipes process id; both are what the chat shell
 * holds as `session.sessionId`. The daemon owns every fact (`ChatPlaces`): this store only keeps the last place it
 * heard for each chat.
 *
 * Heard from: `acp:created` / `acp:attached` and the `/claude` `process:spawned` / `process:attached` replies (the place
 * as it stood, no git yet on a first start), `acp:placeChanged` / `process:placeChanged` (pushed after a turn's end
 * or an attach when the place or its git state moved), and the answer to an explicit {@link refresh}.
 */
import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { parseChatPlace, type ChatPlace } from '$lib/utils/chat-place';

/** How the place was heard: decides which request reads it again. */
export type ChatPlaceKind = 'acp' | 'process';

interface PlacePayload {
  sessionId?: string;
  processId?: string;
  place?: unknown;
}

/** Chats remembered at most; the oldest is forgotten first. */
const MAX_CHATS = 256;

function createChatPlacesStore() {
  let places = $state<Record<string, ChatPlace>>({});
  // Plain: read only by refresh(), never rendered.
  const kinds = new Map<string, ChatPlaceKind>();
  let unsubs: Array<() => void> = [];

  function record(id: string | undefined, kind: ChatPlaceKind, raw: unknown) {
    if (!id) return;
    const place = parseChatPlace(raw);
    if (!place) return;
    kinds.delete(id);
    kinds.set(id, kind);
    let next: Record<string, ChatPlace> = { ...places, [id]: place };
    if (kinds.size > MAX_CHATS) {
      const oldest = kinds.keys().next().value as string;
      kinds.delete(oldest);
      const { [oldest]: _gone, ...rest } = next;
      next = rest;
    }
    places = next;
    flushSync();
  }

  function forget(id: string | undefined) {
    if (!id || !(id in places)) return;
    kinds.delete(id);
    const { [id]: _gone, ...rest } = places;
    places = rest;
    flushSync();
  }

  /**
   * Asks the chat's host to read its place now (git included) and records the answer. `sessionManagerId` routes a
   * `/claude` chat's request to the host it runs on; an ACP chat's is routed by its session. False when the host
   * could not answer (it keeps the last place heard).
   */
  async function refresh(id: string, sessionManagerId?: string | null): Promise<boolean> {
    const kind = kinds.get(id);
    if (!kind) return false;
    const outcome = kind === 'acp'
      ? await tryRequest<PlacePayload>('acp:place', { sessionId: id }, { timeoutMs: 15_000 })
      : await tryRequest<PlacePayload>('process:place',
        sessionManagerId ? { processId: id, sessionManagerId } : { processId: id }, { timeoutMs: 15_000 });
    if (!outcome.ok) return false;
    record(id, kind, outcome.value.place);
    return true;
  }

  return {
    /** The last place heard for a chat, or null. */
    get(id: string | null | undefined): ChatPlace | null {
      return id ? places[id] ?? null : null;
    },
    record,
    forget,
    refresh,
    start() {
      if (unsubs.length) return;
      try {
        unsubs = [
          on<PlacePayload>('acp:created', (p) => record(p.sessionId, 'acp', p.place)),
          on<PlacePayload>('acp:attached', (p) => record(p.sessionId, 'acp', p.place)),
          on<PlacePayload>('acp:placeChanged', (p) => record(p.sessionId, 'acp', p.place)),
          // A PTY's spawn and attach carry no place: only pipes chats are recorded.
          on<PlacePayload>('process:spawned', (p) => record(p.processId, 'process', p.place)),
          on<PlacePayload>('process:attached', (p) => record(p.processId, 'process', p.place)),
          // An ended chat keeps its place: its transcript is still on screen, and the list is bounded.
          on<PlacePayload>('process:placeChanged', (p) => record(p.processId, 'process', p.place))
        ];
      } catch (err) {
        // No message bus yet (a unit test's hoisted `messages` mock, SSR): a test that needs the events calls start().
        for (const u of unsubs) u();
        unsubs = [];
        // eslint-disable-next-line no-console
        console.warn('[chat-places] could not subscribe to place events', err);
      }
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      places = {};
      kinds.clear();
    }
  };
}

export const chatPlaces = createChatPlacesStore();
chatPlaces.start();

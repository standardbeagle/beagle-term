import { flushSync } from 'svelte';
import { on, send } from './messages';
import type { EnvironmentInfo } from '$lib/types';

/**
 * Ceiling on sessions with environment info held. Session-manager ids are minted per connect, so
 * a page open for days sees an unbounded number of them; `sm:disconnected` retires each one, and
 * this bounds what a missed disconnect can leave behind. The least recently updated go first.
 */
export const MAX_ENVIRONMENT_SESSIONS = 128;

function createEnvironmentStore() {
  // Per-session environment info keyed by PS sessionId.
  // Multiple desktops can have independent sessions — each gets its own env state.
  let infoBySession = $state<Map<string, EnvironmentInfo>>(new Map());
  // Latest received (fallback for legacy callers that don't scope to a session).
  let latestInfo = $state<EnvironmentInfo | null>(null);
  let unsubs: (() => void)[] = [];

  /** Writes one session's entry as the most recent, evicting the oldest beyond the cap. */
  function put(sessionId: string, info: EnvironmentInfo) {
    const next = new Map(infoBySession);
    next.delete(sessionId);
    next.set(sessionId, info);
    while (next.size > MAX_ENVIRONMENT_SESSIONS) {
      const oldest = next.keys().next().value;
      if (oldest === undefined) break;
      next.delete(oldest);
    }
    infoBySession = next;
  }

  function initialize() {
    cleanup();

    unsubs.push(on<EnvironmentInfo & { sessionId?: string }>('environment:info', (payload) => {
      const { sessionId, ...info } = payload;
      if (sessionId) {
        // Session-specific update: only update per-session map, never latestInfo.
        // latestInfo is global fallback — polluting it with session-specific data
        // causes all desktops to share the CWD of whichever ran a command last.
        put(sessionId, info);
      } else {
        latestInfo = info;
      }
    }));

    // The session manager is gone; its id is never reused (minted per connect), so its entry
    // could only ever be read again by mistake.
    unsubs.push(on<{ sessionManagerId?: string }>('sm:disconnected', (payload) => {
      const id = payload?.sessionManagerId;
      if (!id || !infoBySession.has(id)) return;
      const next = new Map(infoBySession);
      next.delete(id);
      infoBySession = next;
      flushSync();
    }));

    // No unscoped request here. An unscoped getEnvironment resolves the literal session id
    // "default" on the backend (EnvironmentHandler: GetContext(sessionId ?? "default")), and
    // SessionContextManager refuses it — every session routes through a bridge, so "default" is
    // never registered. The call could therefore only ever fail, which it did on EVERY page
    // load: "Error handling 'getEnvironment': Session 'default' is not registered." It also
    // never populated latestInfo, because a failed request sends no reply.
    //
    // Environment is session-scoped in this app. Callers that have a session ask for it with
    // refresh(sessionId); the subscription above fills the per-session map as sessions report.
  }

  function cleanup() {
    for (const unsub of unsubs) unsub();
    unsubs = [];
  }

  function refresh(sessionId?: string | null) {
    send('getEnvironment', sessionId ? { sessionId } : {});
  }

  /**
   * Patch just the cwd for a session. Used after each command completes — the
   * authoritative post-command cwd arrives on sm:complete (the session server
   * tracks it per command), and querying getEnvironment for it is unreliable
   * because the env context and the sm execution session can diverge by id.
   */
  function setCwd(sessionId: string, cwd: string) {
    if (!sessionId || !cwd) return;
    // Merge the cwd patch over the existing per-session entry, or fall back to the
    // global latestInfo, so user/home/powerShellVersion/gitBranch survive. A bare
    // { cwd } entry would win over the latestInfo fallback in getInfo and blank
    // those fields until the next environment:info arrives (StatusBar 'PS ...',
    // lost ~ collapse + git branch in the prompt).
    const base = infoBySession.get(sessionId) ?? latestInfo;
    put(sessionId, base ? { ...base, cwd } : ({ cwd } as EnvironmentInfo));
  }

  function getInfo(sessionId?: string | null): EnvironmentInfo | null {
    if (!sessionId) return latestInfo;
    return infoBySession.get(sessionId) ?? latestInfo;
  }

  /**
   * Strictly session-scoped env info — NO latestInfo fallback. For consumers where another
   * session's data is worse than none (e.g. the file-tree root: falling back to the app-startup
   * global cwd would mount a real tree — and issue list/watch RPCs — on the wrong path, possibly
   * on the wrong host). Returns null until this session's own environment has arrived.
   */
  function getSessionInfo(sessionId?: string | null): EnvironmentInfo | null {
    if (!sessionId) return null;
    return infoBySession.get(sessionId) ?? null;
  }

  return {
    // Legacy accessor: returns the most recently received env info.
    // Prefer getInfo(sessionId) when you have a session in scope.
    get info() {
      return latestInfo;
    },
    initialize,
    cleanup,
    refresh,
    setCwd,
    getInfo,
    getSessionInfo,
    /** Sessions with info held. Test/diagnostic use. */
    get sessionCount() {
      return infoBySession.size;
    }
  };
}

export const environmentStore = createEnvironmentStore();

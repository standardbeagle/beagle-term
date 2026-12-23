import { flushSync } from 'svelte';
import { on, send } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import type { EnvironmentInfo, RepoIdentity } from '$lib/types';

/** A repository identity as the daemon delivers it, with the session sequence it rode on (B1). */
export interface RepoDelivery {
  repo?: RepoIdentity | null;
  repoSeq?: number | null;
}

/**
 * Ceiling on sessions with environment info held. Session-manager ids are minted per connect, so
 * a page open for days sees an unbounded number of them; `sm:disconnected` retires each one, and
 * this bounds what a missed disconnect can leave behind. The least recently updated go first.
 */
export const MAX_ENVIRONMENT_SESSIONS = 128;

/**
 * An `environment:info` reply over the entry a completion or a connect already delivered.
 *
 * It describes the folder the session was in when the daemon was asked. A command that completed since then has
 * reported a newer folder, so that report's folder, branch and repository stay: taken from the reply, the branch
 * would go missing or be the old folder's until the next command. An older daemon sends no sequence; there, a reply
 * for another folder is the late one.
 */
function overHeld(held: EnvironmentInfo, info: EnvironmentInfo): EnvironmentInfo {
  const seq = typeof info.repoSeq === 'number' ? info.repoSeq : undefined;
  const sameFolder = info.cwd === held.cwd;
  const late = seq !== undefined && held.repoSeq !== undefined ? seq < held.repoSeq : !sameFolder;
  if (late) {
    const { cwd, gitBranch, gitRepo, repo, repoSeq } = held;
    return { ...info, cwd, gitBranch, gitRepo, repo, repoSeq };
  }
  // The identity is the daemon's own message, which this one never carries: kept for the folder it was read for.
  return { ...info, repo: info.repo ?? (sameFolder ? held.repo : undefined), repoSeq: seq ?? held.repoSeq };
}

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

    unsubs.push(on<EnvironmentInfo & { sessionId?: string; fallback?: boolean }>('environment:info', (payload) => {
      const { sessionId, fallback, ...info } = payload;
      if (sessionId) {
        // Session-specific update: only update per-session map, never latestInfo.
        // latestInfo is global fallback — polluting it with session-specific data
        // causes all desktops to share the CWD of whichever ran a command last.
        const held = infoBySession.get(sessionId);
        // The backend could not ask the daemon: what it filled in is a guess, and never beats what a command or an
        // earlier reply reported. The branch, which it cannot know, went missing from the bar this way.
        if (held && fallback) put(sessionId, { ...info, ...held });
        else put(sessionId, held?.repo !== undefined || held?.repoSeq !== undefined ? overHeld(held, info) : info);
      } else {
        latestInfo = info;
      }
    }));

    // The session manager is gone; its id is never reused (minted per connect), so its entry
    // could only ever be read again by mistake.
    unsubs.push(onSessionManagerGone((id) => {
      if (!infoBySession.has(id)) return;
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
  function setCwd(sessionId: string, cwd: string, delivery?: RepoDelivery) {
    if (!sessionId || !cwd) return;
    const held = infoBySession.get(sessionId);
    const seq = typeof delivery?.repoSeq === 'number' ? delivery.repoSeq : undefined;
    // Older than what is held: a completion overtaken by a later one (or by a connect reply).
    // Its cwd is as stale as its identity, so the whole delivery is dropped.
    if (seq !== undefined && held?.repoSeq !== undefined && seq < held.repoSeq) return;

    // Merge the cwd patch over the existing per-session entry, or fall back to the
    // global latestInfo, so user/home/powerShellVersion survive. A bare
    // { cwd } entry would win over the latestInfo fallback in getInfo and blank
    // those fields until the next environment:info arrives (StatusBar 'PS ...',
    // lost ~ collapse in the prompt).
    //
    // The git fields are NOT carried forward (spec §6.1). They describe a directory, and the
    // cwd has just changed — or may have; a `git switch` changes them without any `cd`. Copied
    // from latestInfo they described ANOTHER session's directory. They are set only from an
    // identity delivered in this same message; without one the repository is unknown.
    const base = held ?? latestInfo;
    const { gitBranch: _branch, gitRepo: _gitRepo, repo: _repo, repoSeq: _seq, ...rest } =
      base ?? ({} as Partial<EnvironmentInfo>);
    const next = { ...rest, cwd } as EnvironmentInfo;
    const repo = delivery?.repo ?? undefined;
    if (repo) {
      next.repo = repo;
      if (repo.state === 'repo') {
        if (repo.branch) next.gitBranch = repo.branch;
        if (repo.root) next.gitRepo = repo.root;
      }
    }
    const keptSeq = seq ?? held?.repoSeq;
    if (keptSeq !== undefined) next.repoSeq = keptSeq;
    put(sessionId, next);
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

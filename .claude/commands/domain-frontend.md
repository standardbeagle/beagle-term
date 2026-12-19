# Frontend Domain Guide

You are working on BeagleTerm's Svelte 5 frontend. Before making changes, review this checklist.

## Architecture Overview

- **Framework**: Svelte 5 with runes ($state, $derived, $effect, $props)
- **Build**: Vite 6 on :5273, proxies /ws to backend on :5280
- **Tests**: Vitest 3 — run with `cd src/BeagleTerm.Frontend && pnpm test --run`
- **Communication**: MessageBridge singleton — `send(type, payload)` / `on(type, handler)`
- **State**: `.svelte.ts` store files with createXxxStore() factory pattern

## Key Files

- `src/lib/stores/messages.ts` — MessageBridge singleton (send/on, not reactive)
- `src/lib/stores/desktop.svelte.ts` — desktops, processes, execution history (~862 lines;
  still the largest store — extract to a peer sub-store rather than growing it)
- `src/lib/stores/pty.svelte.ts` — PTY sessions, xterm, rich/raw mode
- `src/lib/stores/ai-chat.svelte.ts` — agent chat (Claude, ACP) session lifecycle
- `src/lib/stores/session-manager.svelte.ts` — session manager connections
- `src/lib/stores/connection.svelte.ts` — connection state tracking
- `src/lib/stores/execution-actions.svelte.ts` — execute commands, render state
- `src/lib/stores/plugins.svelte.ts` — plugin registry, widget loading
- `src/lib/components/widgets/WidgetRenderer.svelte` — dynamic widget dispatch
- `src/lib/types/index.ts` — TypeScript types for messages and payloads
- `vite.config.ts` — dev server, proxy config, build output

## Pre-Change Checklist

- [ ] Read the target file(s) before modifying
- [ ] Use `flushSync()` for state mutations in WebSocket/message handlers (outside Svelte event system)
- [ ] NEVER store visual state in DOM attributes (dataset.*) or inline styles — use ExecutionRenderState
- [ ] Clean up ALL resources in onMount return: ResizeObserver, setTimeout, setInterval, on() subscriptions
- [ ] Use `destroyed` flag to guard deferred callbacks (setTimeout, ResizeObserver, async)
- [ ] Generate correlationId BEFORE sending session create requests — filter on it, never null === null
- [ ] Command type resolution owned by backend — don't maintain frontend TUI command lists
- [ ] Don't add new functions to desktop.svelte.ts — extract to specific stores
- [ ] All PTY sessions start inline (300px), never auto-fullscreen, same behavior for all connection types — except an AGENT terminal (the daemon's activity `agent`), which the agent detail view draws one pane tall under its notice carousel, in the flow of the transcript so the output above and below stays a scroll away (`agent-detail.svelte.ts`, by program, never by transport)
- [ ] Keep backend port (5280), Vite proxy, and Playwright baseURL in sync

## Store Pattern

```typescript
function createXxxStore() {
  let value = $state<Type>(initial);
  let unsubscribes: (() => void)[] = [];

  function initialize() {
    cleanup();
    unsubscribes.push(on<PayloadType>('msg:type', (p) => {
      flushSync(() => { value = newValue; });
    }));
  }

  function cleanup() {
    unsubscribes.forEach(u => u());
    unsubscribes = [];
    value = initial;
  }

  return {
    get value() { return value; },
    initialize,
    cleanup,
  };
}
export const xxxStore = createXxxStore();
```

## Test Pattern

```typescript
const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  })
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach(h => h(payload));
}
```

## Widget System

To add a new widget:
1. Create `XxxWidget.svelte` in `src/lib/components/widgets/`
2. Add loader to `WidgetRenderer.svelte` widgetLoaders map
3. Backend converter must set `Widget = "xxx"` on ObjectData
4. Add to `WidgetKind` type in `types/index.ts`

## Testing Requirements

- All 1751+ frontend tests must pass: `pnpm test --run`
- Multi-desktop tests required for session features (test-multi-desktop rule)
- Test store cleanup/initialize cycle in beforeEach
- Use `emit()` helper to simulate backend messages
- stderr noise from desktop.test.ts workspace:error cases is expected

## Common Pitfalls

- Forgetting flushSync in message handlers — state updates don't reach DOM
- Storing state in DOM — lost on desktop switch (Svelte destroys/recreates components)
- Not cleaning up subscriptions — leaked handlers accumulate on desktop switches
- Using null === null for session filtering instead of correlationId
- Adding to god objects (desktop.svelte.ts) instead of extracting to specific stores

# Watching a browser panel (`browser watch`)

`bctl browser watch --panel <id> --json` streams one browser panel's telemetry as it happens: the
page's console output, its uncaught errors, the network requests it makes and their responses, its
navigations and load state, and the panel closing. It lets a tool (agnt, for one) record what a page
does without proxying the page itself — which matters for pages a tool cannot proxy, such as a
third-party sign-in page or a page the tool did not start.

`console` and `network` (the existing verbs) are still the way to read what already happened; a watch
is what happens next, pushed.

## Where the data comes from

The panel lives in the window, so the collection is there and kept small; the subscription and the fan-out
are in the daemon, the way every other browser verb flows.

- **The page** (`App/Browser/bridge.js`, injected by the panel's proxy) already wrapped `console`,
  `fetch` and `XMLHttpRequest` for the `console` / `network` verbs. It now also batches each event
  (at most every 100 ms, at most 300 held — past that they are counted, not kept) and posts the batch
  to the window. Other loads (scripts, styles, images) come from the resource timing the browser keeps
  anyway. Navigations come from the history API, `popstate` / `hashchange`, and each new document's
  load states.
- **The window's page** (`browser-panels.svelte.ts`) forwards a batch only while some daemon watches
  that panel, after turning the proxy's loopback addresses back into the real ones.
- **The GUI backend** (`BrowserTelemetryRelay`) holds one **lease** per daemon per panel. It sanitizes
  every event (below) before it leaves the window's machine — a daemon may be on an SSH host — and
  sends it to that daemon as `browser.telemetry`, one batch in flight per lease, a capped backlog
  (1000) behind it. What does not fit is counted and reported as `dropped`.
- **The daemon** (`BrowserWatchRpcHandler`) keeps the watchers. One panel watched by several clients
  is streamed from the window once. It renews the lease every 20 s (a lease lives 60 s), so a daemon
  that went away stops costing the window anything within a minute.

## A watcher cannot slow the page

Each watcher has its own bounded queue (`BrowserWatcher.QueueCapacity`, 256 lines) drained by its own
writer task. Offering a line never waits. Two things keep a slow watcher's queue small and its picture
right:

- **Coalescing.** A console line identical (level, text, source) to the last line still waiting in the
  queue is folded into it as `repeat`.
- **Resync.** A line that does not fit empties the queue, and a `resync` line takes its place with how
  many lines were `lost` and where the page is now. The dropped lines' numbers are not reused, so a jump
  in `seq` is visible, and the line after a jump is always the `resync`.

A `resync` also marks loss before the daemon: `reason: "source"` when the page, the window or the relay
had to drop events (`lost` counts them), `reason: "restarted"` when the window had stopped reporting
the panel and started again (it reloaded; nothing in between was seen).

## What is and is not sent

A browser panel may be showing a sign-in page. Every event is rebuilt from an allowlist of fields per
type (`BrowserTelemetry.Sanitize`, in `BeagleTerm.Core`), in the GUI backend before it leaves the
window's machine and again in the daemon per watcher. A field it does not name is never copied.

Never sent:

- **Cookies.** The page cannot read `HttpOnly` cookies, nothing reads `document.cookie`, and a
  `Cookie` / `Set-Cookie` header is redacted even with `--bodies`.
- **Form values.** Nothing reads input fields. A form `POST` body is a body (below).
- **Headers and bodies**, request or response, unless the watch asked for `--bodies`.
- **User and password in a URL** (`https://user:pass@host/`), removed from every URL.
- **Credential parameters in a URL**: the values of query and fragment parameters named like a
  credential are replaced with `[redacted]` in every URL the stream carries — `code`, `access_token`,
  `id_token`, `refresh_token`, `client_secret`, `password`, `api_key`, `session…`, `…token…`,
  `…secret…`, `sig`, `signature`, `assertion`, `SAMLResponse` and the like
  (`BrowserTelemetry.IsSecretName`). The parameter's name stays, so a callback is still recognisable.
- **Bearer/basic credentials and JWTs in free text** (console text, error messages, stacks, bodies),
  replaced with `[redacted]`.
- **A terminal's process token**, anywhere in a line (the daemon's one token redaction).

With `--bodies`, sent and bounded: request and response headers (64 at most, 1 KB a value) with the value
of every credential header replaced (`Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`,
`X-Api-Key`, and any header whose name says token, secret, session, auth, api-key, password, signature,
credential or csrf); text bodies of `fetch` / XHR (8 KB, then `bodyTruncated`) with the values of
credential keys replaced in a JSON or form body (`{"password":"[redacted]"}`). Binary bodies are not
read. Bodies are captured only once the window has told the page, so the first requests of a freshly
loaded document can arrive without them.

Sent as the page produced it: console text and error messages (bounded, with the redactions above).
A page that logs a secret in some other shape logs it to the watcher too.

## Who may watch

The same rule as the panel read verbs (`console`, `network`): any authenticated client of the daemon,
through the same window call. The caller is who its token (`BEAGLE_PROCESS_TOKEN`) proves; that process
id goes to the window as the call's caller, and nothing the caller claims is read. Only the window that
answered a watch may feed its panel: `browser.telemetry` from any other client is refused
(`not-window`), and a window's telemetry for a panel nobody here watches is answered `watched: false`.

Refusals, each with `data.reason`:

| reason       | when |
|--------------|------|
| `no-window`  | no BeagleTerm window is attached to this host's daemon |
| `not-found`  | the window has no such panel (or no panel at all, without `--panel`) |
| `timeout`    | the window did not answer |
| `limit`      | 16 watches per connection, 128 per daemon |
| `bad-params` | an unknown `types` entry, or a bad panel id |
| `not-window` | `browser.telemetry` from a client that is not the panel's window |

A panel only reports while its page is loaded. Inactive desktop tabs stay mounted and keep
reporting; a panel has no page if its desktop is not a tab (detached), its address could not be
proxied, or it has not loaded yet.

## Wire

Discovery: `server.capabilities` lists the method `browser.watch` and the feature `browser.watch.bodies`
(the `--bodies` opt-in); `bctl capabilities` reports them as `browser.watch` and `browser.watch.bodies`.

Request `browser.watch {panelId?, types?, bodies?}` → `{watchId, panelId, url, title, loadState, types,
bodies, daemonInstanceId}`; the lines then arrive as notifications `browser.watchEvent {watchId, event}`.
`browser.unwatch {watchId}` → `{unwatched}`; closing the connection ends every watch it holds. The stream
ends after `closed`.

From the window: `window.call {domain:"browser", cmd:"watch", args:{panelId, bodies, leaseMs}}` (answered
`{panelId, url, title, loadState, watching}`) and `cmd:"unwatch"`; telemetry as `browser.telemetry
{panelId, events, dropped}` → `{accepted, watched}`. Inside the window: `browser:command` `watch` /
`unwatch`, the page's `telemetry` command, and `browser:telemetry` from the page to the backend.

## Line format (`--json`)

One JSON object per line. Every line has `type`, `seq` (per watch, from 1) and `at` (unix ms; when the
page saw it, on the window's clock).

```json
{"type":"start","seq":1,"at":1764400000000,"panelId":"browser-m1x-1","types":["console","errors","nav","network"],"bodies":false,"url":"http://localhost:5173/","loadState":"complete","title":"App"}
{"type":"console","seq":2,"at":1764400000100,"level":"warn","text":"deprecated prop","repeat":3}
{"type":"error","seq":3,"at":1764400000200,"kind":"error","message":"TypeError: x is undefined","source":{"url":"http://localhost:5173/src/app.js","line":12,"col":7},"stack":"TypeError: ..."}
{"type":"request","seq":4,"at":1764400000300,"id":"r7","method":"POST","url":"http://localhost:5173/api/login","initiator":"fetch"}
{"type":"response","seq":5,"at":1764400000340,"id":"r7","method":"POST","url":"http://localhost:5173/api/login","initiator":"fetch","status":200,"durationMs":40,"size":512,"mimeType":"application/json"}
{"type":"nav","seq":6,"at":1764400000400,"kind":"push","url":"http://localhost:5173/home","title":"Home"}
{"type":"load","seq":7,"at":1764400000500,"state":"complete","url":"http://localhost:5173/home","title":"Home","status":200}
{"type":"resync","seq":20,"at":1764400001000,"reason":"gap","lost":12,"url":"http://localhost:5173/home","loadState":"complete","title":"Home"}
{"type":"closed","seq":21,"at":1764400002000,"reason":"panel-closed"}
```

- `start`: the first line. Where the panel is, and what this watch selected.
- `console`: `level` is `log`, `info`, `warn`, `error` or `debug`; `text` the arguments as the page
  formatted them (4000 chars at most); `repeat` when identical lines were folded.
- `error`: an uncaught exception (`kind: "error"`, with `source` when the browser gave one) or an
  unhandled promise rejection (`kind: "unhandledrejection"`); `stack` when there is one.
- `request` / `response`: `id` pairs them (a response with no request is a resource the page loaded
  — `initiator` is `script`, `img`, `css`, `link`, …). `status` is 0 or absent with `error` for a
  network failure; `durationMs`, `size` (bytes, when known) and `mimeType` on responses. With
  `--bodies`: `headers` (an object, lower-case names), `body`, `bodyTruncated`.
- `nav`: `kind` is `load` (a new document), `push` / `replace` (history API), `pop`, `hash`, or
  `leave` (the document is unloading).
- `load`: the document's `state`: `loading`, `interactive`, `complete`; `status` is the document's
  HTTP status when the browser reports it.
- `resync`: `reason` `gap` (this watcher fell behind), `source` (events dropped before the daemon) or
  `restarted` (the window started reporting again); `lost` how many lines; `url`, `title`, `loadState`
  where the page is now.
- `closed`: the last line. `reason`: `panel-closed`, `desktop-closed` (its desktop was closed or shut
  down), or `window-gone` (the window holding it disconnected).

`--types` picks groups: `console` (console lines and uncaught errors), `errors` (uncaught errors only),
`network`, `nav` (nav and load). `start`, `resync` and `closed` are always sent.

## CLI

    bctl browser watch [--panel <id>] [--json] [--types console,errors,network,nav] [--bodies]
                            [--count N] [--timeout <s>] [--host <uri>]

Without `--json` each line is one readable row (`[warn] …`, `-> GET …`, `<- 200 GET … 40ms 512B`,
`== nav push …`, `!! resync (gap, lost 12) at …`). Exit 0 when the stream closes or after `--count`
lines, 124 on `--timeout`, 125 when there is no such panel.

## MCP

`ui {domain:"browser", cmd:"watch", args:{panel?, types?, bodies?, wait_seconds?}}` is the same subscription
as a long-poll (a verb of the one `ui` tool, like every browser verb, not a tool of its own). The MCP
server keeps the subscription between calls (keyed by host, panel, types and bodies; dropped after 10
idle minutes, at most 8): the first call returns the `start` line at once, each later call returns every
line since the previous one, waiting up to `wait_seconds` (default 30, at most 300) when there is none.
The answer is `{watchId, panelId, events: [lines…], lost?, closed?, timedOut?}`; `lost` counts lines the
server dropped because nobody collected them (500 are held).

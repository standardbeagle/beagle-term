# W3 contract: pairing, device sessions, and the web socket

This is the client-facing contract that W3 (`feat/web-pairing`) ships and that W4 (`/m/`, `src/mobile/**`) codes
against. W3 owns everything server-side: the web host's HTTP API, the cookie, the WebSocket, the per-device
gate, the device table and Settings → Remote access. W4 owns `mobile.html`, `src/mobile/**` and the mobile
stores. A change to anything here is made in this file first.

Paths are relative to the repository root. "The host" is `beagle-web` (`src/BeagleTerm.Web`).

## 1. Origins and pages

The phone reaches the host at `https://<machine>.<tailnet>.ts.net:8443` (`tailscale serve` → `http://127.0.0.1:<port>`).
Tests use `http://127.0.0.1:<port>` directly. Every rule below holds for both.

| Path | What the host serves |
| --- | --- |
| `/` | `302` to `/m/` |
| `/m`, `/m/` | `mobile.html` from the wwwroot (W4 builds it; 404 until it exists) |
| `/pair` | `pair.html` (W3): reads the code from `location.hash` (`#c=<code>`), pairs, then goes to `/m/` |
| `/frame.html` | the empty page a program's page is drawn in ([surfaces](../../features/surfaces.md), Frames), with headers of its own |
| `/assets/*`, other static files | the built frontend, as in W2 |
| `/api/*` | §2 |
| `/ws` | §3 |
| `/session-file`, `/plugins/*` | always 404 |

Headers on every response but `/frame.html` (W2): `Content-Security-Policy: default-src 'self'; img-src 'self' data:`,
`Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`. **No CORS header, ever.**
Under that CSP a page may not use inline `<script>`, inline `<style>`, or `style="…"` attributes set from markup
(the CSSOM, `el.style.x = …`, is allowed). `connect-src` falls back to `'self'`, which covers same-host `wss:`.

## 2. HTTP API

Every `/api/*` request:

- `Host` must be on the allowlist (`127.0.0.1:<port>`, or a configured `name:8443`). Otherwise `400`.
- A `POST` must carry an `Origin` that matches exactly (`http://127.0.0.1:<port>` or `https://<name>:8443`),
  `Content-Type: application/json`, and a body of at most 16 KiB. Otherwise `403` / `415` / `413`.
- Errors are JSON: `{"error": "<code>"}`. The codes are fixed words, listed per endpoint. Nothing else is said.
- `429` carries `Retry-After` (seconds).

No secret goes in a URL, with one exception: the ticket of a localhost page (§2.6), which works once and for a
minute. The pairing code travels in the fragment (never sent to the server by the browser) and then in a POST body.

### 2.1 Pairing

The desktop shows a QR code for `https://<host>.ts.net:8443/pair#c=<code>`. `<code>` is 26 characters of
lowercase Crockford base32 (128 random bits). It is single use, lives 5 minutes, and allows at most 3 pairing
attempts (an attempt is a `POST /api/pair` with that code; a deny or a timeout uses one).

**`POST /api/pair`**

```json
{ "code": "<26 chars>", "publicKeyJwk": { "kty": "EC", "crv": "P-256", "x": "<b64url>", "y": "<b64url>" }, "label": "iPhone" }
```

- `publicKeyJwk`: the public half of a non-extractable WebCrypto ECDSA P-256 key. Only `kty`, `crv`, `x`, `y`
  are read; `x`/`y` must decode to 32 bytes each and the point must be on the curve.
- `label`: 1–40 characters after trimming; control characters are stripped. The desktop shows it.
- `201` → `{ "pairingId": "<opaque>", "fingerprint": "ABCD-EFGH", "expiresAt": "<ISO-8601>" }`.
  The desktop window now shows an approval card with the same fingerprint (§2.2). `expiresAt` is 120 s out.
- `400 bad-request` (shape), `403 bad-code` (unknown, expired, used or out of attempts — one word for all),
  `409 busy` (this code already has a pairing waiting), `429 rate-limited` (5 per minute per peer),
  `503 too-many-devices` (20 active devices), `503 unavailable` (the host cannot reach the local session server).

**`POST /api/pair/status`** `{ "pairingId": "…" }`

- `200` → `{ "state": "pending" }` | `{ "state": "approved", "deviceId": "d_…", "scopes": ["observe","respond"] }`
  | `{ "state": "denied" }` | `{ "state": "expired" }`.
- `404 unknown` for an id that never existed or was settled more than 5 minutes ago. Poll every 1–2 s.

**Fingerprint.** `fingerprint` is computed from the key alone, so the phone computes it itself and shows it
before the server answers: the RFC 7638 JWK thumbprint (SHA-256 over
`{"crv":"P-256","kty":"EC","x":"…","y":"…"}`, those members in that order, no spaces), its first 5 bytes as
uppercase Crockford base32 (8 characters), split `XXXX-XXXX`. `$lib/web/device-auth.ts` exports
`fingerprintOf(jwk)`.

### 2.2 The approval card (desktop only)

A pairing waits for the user in the LOCAL desktop window: a card with the label, the fingerprint, Allow and
Deny, and a 120 s countdown. A phone, an agent or any other client cannot answer it (the session server
refuses `webdevice.answer` from anything but the local window). No answer in 120 s is a deny.

A web host on a computer with no desktop window asks its own computer's session server (DESIGN.md, "Pairing from
another computer"), and the card appears in every desktop window attached to that session server, naming the host.

### 2.3 Device session

The phone keeps `{ deviceId, key }` in IndexedDB (database `beagle-web`, store `device`, key `current`); the
private key is a non-extractable `CryptoKey`. To get a session:

**`POST /api/session/challenge`** `{ "deviceId": "d_…" }`

- `200` → `{ "nonce": "<b64url, 32 bytes>", "expiresAt": "<ISO-8601>" }` (single use, 60 s).
- `401 unknown-device` (never paired, revoked or expired — re-pair), `429 rate-limited` (30 per minute per device).

**`POST /api/session`** `{ "deviceId": "d_…", "nonce": "…", "signature": "<b64url>" }`

- `signature`: ECDSA P-256 / SHA-256 in WebCrypto's raw form (r‖s, 64 bytes), over the UTF-8 bytes of
  `beagleterm-session-v1\n<nonce>\n<origin>` where `<origin>` is `location.origin` (it must equal the request's
  `Origin` header).
- `200` → `{ "deviceId", "label", "scopes", "expiresAt" }` and
  `Set-Cookie: __Host-bt_session=<opaque>; Path=/; Max-Age=43200; HttpOnly; Secure; SameSite=Strict`.
- `401 bad-signature` | `401 unknown-device` | `401 bad-nonce` (unknown, used or expired: ask for a new one).

**`GET /api/session`** (the cookie rides along) → `200 { "deviceId", "label", "scopes", "expiresAt",
"mayMovePlan", "mayAnswerPrompt" }` or `401 no-session`. `mayMovePlan` says whether the device gate lets this device send `plan:move` (the `agents` scope), and `mayAnswerPrompt` the same for `project:answerPrompt` (the `respond` scope). A cookie is bound to its device: a revoked device's cookie stops working at once.

**`POST /api/session/end`** → `204`, the session is dropped and the cookie cleared.

The cookie lasts 12 h from when it was issued. "Silent re-signing" is the client's: when `GET /api/session` or the
socket says the session is gone, run challenge + session again with the stored key — no user action. Only
`401 unknown-device` means the device must pair again. `ensureDeviceSession()` in `$lib/web/device-auth.ts` does
exactly this and returns `'ok' | 'unpaired' | 'offline'`.

A device that is not used for 90 days expires (it reads as revoked).

### 2.4 Web Push (W6)

Every `/api/push*` request needs a live session cookie (`401 no-session`) and the `observe` scope; a POST also
needs the exact Origin, as above. A device manages only its own subscription (at most one: a device is one browser).

**`GET /api/push`** → `{ "publicKey": "<b64url, 65-byte P-256 point>", "subscribed": bool, "includeName": bool,
"state": "none"|"subscribed"|"failing" }`. `publicKey` is the web host's VAPID key, the `applicationServerKey` to
subscribe with. `subscribed` is false for a subscription made under an older key (the page subscribes again).

**`POST /api/push/subscribe`** `{ "endpoint", "keys": { "p256dh", "auth" }, "includeName"? }` — the browser's
`PushSubscription.toJSON()` plus the opt-in → the `GET` payload. `400 bad-endpoint` unless the endpoint is `https`,
on the default port, a host name (never an address) under a known push service (FCM, Mozilla autopush, Apple, WNS);
`400 bad-key` for a `p256dh` that is not a P-256 point or an `auth` that is not 16 bytes.

**`POST /api/push/settings`** `{ "includeName": bool }` → the `GET` payload; `409 not-subscribed`.

**`POST /api/push/unsubscribe`** `{}` → the `GET` payload.

**What is pushed** (RFC 8030/8291/8292: `aes128gcm`, VAPID ES256, `TTL: 3600`, `Urgency: high`, `Topic` = a hash of
the item's process id): `{ "kind", "ref", "count" }`, plus `"name"` only for a device that opted in. `kind` is
`needs-input` | `turn-ended` | `ask` | `consent` | `catch-up` | `test`; `ref` is `term:<processId>` or
`post:<postId>` (null for a test); `count` is how many items need the user now. Nothing from the screen. A tap opens
`/m/#ref=<ref>`. The service worker is `/m/sw.js` (scope `/m/`), the manifest `/m/manifest.webmanifest`.

### 2.5 Approving consent cards (WebAuthn)

A consent card is the session server asking the user whether another client may act on a terminal the window holds
(`UserConsent`, `force:"user"`; AGENTS.md security item 6): a surface with id `beagle-consent-<n>` and carrier `daemon`
on that terminal. A phone answers one only with all three of: the device's `approve` scope (§3.1), a platform credential
it registered (below), and a fresh assertion with user verification for that one answer. Every request here needs a live
session cookie (`401 no-session`); a POST also needs the exact Origin. The RP ID is the host of the request's Origin
(the ts.net name, no port).

**`GET /api/webauthn`** → `{ "registered": bool, "approve": bool, "createdAt": "<ISO-8601>"|null }` — `registered` is
true only for a credential made under this origin's RP ID.

**`POST /api/webauthn/register/options`** `{}` → a `PublicKeyCredentialCreationOptions` with the binary members as
base64url: `{ challenge, rp: { id, name }, user: { id, name, displayName }, pubKeyCredParams: [ES256 (-7), RS256
(-257)], timeout, attestation: "none", authenticatorSelection: { authenticatorAttachment: "platform", userVerification:
"required", residentKey: "discouraged" } }`. The challenge is single use and lives 120 s. Called from the user's tap in
the phone's settings ("Set up Face ID").

**`POST /api/webauthn/register`** `{ clientDataJSON, attestationObject }` (base64url, from the authenticator's
response) → `{ registered: true, approve }`. Verified: `type` `webauthn.create`, our challenge, the exact origin, the RP
ID hash, user presence AND user verification, an attested ES256 or RS256 key. The attestation statement is not checked
("none"). One credential per device: a new one replaces it. Refusals: `401 bad-challenge` | `expired` | `bad-origin` |
`bad-rp` | `no-user-presence` | `no-user-verification` | `bad-attestation`, `400 unsupported-key`.

**`POST /api/webauthn/forget`** `{}` → the `GET` payload; the device's credential is deleted.

**`POST /api/consent/challenge`** `{ ownerProcessId, id, decision: "allow"|"deny", sessionManagerId? }` →
`{ challenge, rpId, allowCredentials: [{ type: "public-key", id }], userVerification: "required", timeout }`. The
challenge is `nonce(16) ‖ SHA-256("beagleterm-consent-v1\n" deviceId "\n" ownerProcessId "\n" id "\n" decision)`: single
use, 60 s, bound to the device, the question and the decision. Refusals: `403 forbidden` (no `approve` scope),
`403 remote-host` (any `sessionManagerId`: a remote host's consent is answered at that computer), `403 not-consent`
(an id that is not `beagle-consent-<digits>` — overuse, auto-continue, an agent's surface), `409 not-registered`,
`400 bad-request`, `429 rate-limited`.

**`POST /api/consent/answer`** `{ ownerProcessId, id, decision, credentialId, clientDataJSON, authenticatorData,
signature }` (the last four base64url from `navigator.credentials.get`) → `{ delivered: true, decision }`. The web host
recomputes the challenge from the request's own question and decision, so an assertion made for another card or the
other decision fails; then checks `type` `webauthn.get`, the exact origin and not cross-origin, the credential's RP ID,
UP and UV, the signature over `authenticatorData ‖ SHA-256(clientDataJSON)` (ES256 DER or RS256 PKCS#1 v1.5), and that
the signature counter moved forward when either side is nonzero; the counter is advanced (compare-and-set) before the
answer is relayed. The answer goes to this computer's session server as the remote window, `surface.action` with
`approvedBy: { deviceId, method: "webauthn" }`; the session server refuses a remote window's consent answer without it
(`verification-required`) and records the device with the outcome. Every refusal consumes the challenge. Refusals: the
challenge ones above, `401 bad-challenge` (unknown, used, or for another card/decision) | `expired` | `bad-credential`
| `bad-signature` | `bad-origin` | `bad-rp` | `no-user-verification` | `sign-count`, `410 gone` (the card is no longer
open), `503 unavailable`.

**`POST /api/scope/challenge`** `{ scope: "chats" }` → the same payload as the consent challenge. The device asks to
have one of its own scopes turned on. The challenge is `nonce(16) ‖ SHA-256("beagleterm-scope-v1\n" deviceId "\n"
scope)`: single use, 60 s. Refusals: `403 forbidden` (no `approve` scope), `403 not-grantable` (any scope but `chats`:
those are turned on at the computer), `409 not-registered`, `400 bad-request`, `429 rate-limited`.

**`POST /api/scope/grant`** `{ scope, credentialId, clientDataJSON, authenticatorData, signature }` →
`{ granted: true, scope }`. Verified as a consent answer is; then the scope is added to the device's row if the row has
`approve` at that moment (else `403 forbidden`), and the device's open sockets have it at once. Every refusal consumes the
challenge; the `401` words are the consent answer's.

Secrets and SSH credential prompts are not consent cards: no scope or assertion reaches `secret:*` or `auth:*`, and a
secret store is approved only by the local window.

### 2.6 Localhost pages

A dev server's page on a computer of the user, opened on the phone (DESIGN.md, "Localhost pages"). Every request needs the
device cookie (`401 no-session`).

**`GET /api/pages`** → `200 { "available": true, "pages": [{ "id", "computer", "port", "loaded" }] }`. `available` is false where
the host opens no pages and for a device without Full terminal. `pages` are those this device has open. `loaded` is true once the
page's cookie came back: until then the browser does not have the page, whether the host has read its ticket or not.

**`POST /api/pages/open`** `{ "sessionManagerId": "host:…" | null, "port": 5173, "path": "/docs?a=b", "over"?: "pg_…" }`

- `sessionManagerId`: the computer, as in §3.3.1; null or absent is the host's own. An id that is not known is refused,
  never answered with this computer: the same port there is another page.
- `path`: path and query as the link had them, 2048 characters at most, without spaces or a backslash.
- `200` → `{ "id", "link", "computer", "port" }`. `link` works once, for 60 seconds, at its own address.
- `409 closes` with `"over": { "id", "computer", "port" }`: every address has had a page on this phone, and this one would get that
  server's. Nothing was closed. The phone names it to the user, whose tab of it has to go, and asks again with `over` set to its `id`.
- `400 bad-request`, `403 scope` (needs Full terminal), `404 not-found` (this host opens no pages), `409 port`
  (BeagleTerm's own, or a usual debugging port), `409 unreachable` (the computer is not known or not connected this way),
  `409 closed` (it closed while it was being opened), `409 full` (16 pages are open on all phones together).

**`POST /api/pages/close`** `{ "id": "pg_…" }` → `204`, also when it was closed already. A device closes its own only.

## 3. The WebSocket

`wss://<host>/ws` (`ws://127.0.0.1:<port>/ws` in tests) — exactly the URL `messages.ts` already derives.

- The upgrade needs a valid `__Host-bt_session` cookie and an `Origin` header that matches exactly (an absent
  Origin is refused here, unlike a GET). No token, code or id in the query string; a query string is refused.
- Refusals happen before the upgrade, as plain HTTP: `401` (no or expired session), `403` (origin, host),
  `429` (the device already has 3 sockets open).
- Frames are the desktop protocol unchanged: text frames of `{ "type": "domain:action", "payload": { … } }`,
  at most 256 KiB inbound. Replies are matched by `correlationId` as everywhere (`rpc.ts`).
- All paired devices share one router (v1): broadcasts reach every device's sockets, replies are matched by
  correlation id.
- **Close codes** the host uses: `4401` session expired or ended (re-sign, then reconnect), `4403` device revoked
  (pair again), `1001` the host is stopping. A device that goes silent (sleep, lost network) is not closed with
  a code: the WebSocket keep-alive (ping every 20 s, 40 s to answer) aborts the socket and frees its slot.
- `messages.ts` reconnects on any close. A mobile shell installs a gate that runs before every connect attempt:
  `messageBridge.setConnectGate(fn)`, where `fn: () => Promise<'connect' | 'wait' | 'stop'>`. `connect` opens the
  socket, `wait` tries again after the usual 2 s, `stop` leaves the link down until `messageBridge.retryConnect()`.
  The natural gate is `ensureDeviceSession()` mapped `ok → connect`, `offline → wait`, `unpaired → stop`.
  Setting the gate drops a socket that is not open yet and reconnects through it, so setting it right after
  import is enough.

### 3.1 What a device may send

Every inbound `type` passes two checks. The router's own gate (`WebHost.Gate`) is the union of every scope and
refuses everything else before any handler — or the fallback, which would take `plugin:*` — sees it. Then the
device's own scopes. A refusal is `{ "type": "error", "payload": { "message": "Not allowed", "code": "forbidden",
"correlationId": … } }`, sent to that socket only.

Scopes: `observe` and `respond` are granted on approval. `terminal` ("Full terminal", W5) is off unless the user
ticks it on the approval card, and can be turned on or off per device in Settings › Remote access at any time
(§3.6). `approve` is off unless the user ticks it on the approval card or turns it on per device in Settings › Remote
access (`remote:setApprove`), and is revocable the same way. `agents` ("Start agents") is off until the user turns it
on per device in Settings › Remote access (`remote:setStartAgents`), and is revocable the same way. `files` ("Transfer
files") likewise (`remote:setFiles`). `chats` ("Agent chats") likewise (`remote:setChats`), and a device with `approve`
may also turn it on for itself with a fresh assertion (`/api/scope/*`, §2.5). `approve`'s socket list is empty: a consent card is answered only
over `/api/consent/*` with a fresh WebAuthn assertion (§2.5), never by a frame — `surface:action` on a `beagle-` id is
refused whatever the device's scopes.

**observe** — read what needs the user, never act:

| Type | Why |
| --- | --- |
| `rpc:cancel` | abandon one's own request |
| `config:trace:subscribe` | `messages.ts` sends it on every connect |
| `desktop:list` | desktop names and their processes, per host (a read: no row is written) |
| `process:unplaced` | terminals no desktop shows (the dock's list; a read) |
| `process:describe-work` | what kind of work each dock item is and how it is drawn (a read) |
| `connections:list` | host state |
| `process:preview` | the redacted prompt lines of a terminal |
| `prompt:get` `{ promptId, sessionManagerId? }` | what a PowerShell console prompt asks (message, fields, choices, `sensitive`), for the card its host notice is drawn as; never an answer, never a masked field's default |
| `process:look` | "the user is looking at these terminals" (settles turn outcomes; reads, never acts) |
| `process:listActivity` `{ needsInput? }` | every live terminal's activity now (§3.4); display fields only, no pid or command line |
| `process:promptCaches` | the paused agents an answer to costs a re-read of their context: a time and a token count each; then `process:promptCache` on change ([prompt-cache-warning](../../features/prompt-cache-warning.md)). A phone cannot set the threshold |
| `process:messages` `{ processId }` | the messages waiting unread in a terminal's mailbox, to look at; it cannot take one. Its reply goes to the asking socket only |
| `surface:list`, `surface:listArchive`, `surface:getArchived` | agents' surfaces |
| `page:read` `{ hash, offset }` | one part of a page a surface or a post shows |
| `notice:list`, `notice:get`, `post:list`, `post:get`, `project:list` | the notice queue |
| `screen:watch` `{ processId, sessionManagerId? }`, `screen:unwatch` `{ watchId }` | W5: a terminal's screen, read-only (§3.6) |
| `backlog:list` `{ project?, sessionManagerId? }` | a host's agent backlog (queued, starting, running), and subscribes to its `backlog:*` pushes |

**respond** — answer an agent's own question:

| Type | Rule |
| --- | --- |
| `surface:action` | refused when the surface is a session-server question (id under the reserved `beagle-` prefix: `UserConsent`, overuse), whatever the scopes — a consent card is answered over §2.5 |
| `surface:dismiss` | allowed for any surface (dismissing a consent card declines it) |
| `notice:answer`, `notice:action`, `notice:dismiss`, `notice:read` | an agent's notice question |
| `post:answer`, `post:action`, `post:dismiss`, `post:read`, `post:snooze` | the same, under the new name; `post:snooze` puts one off until a time |
| `process:settle-outcome` `{ processId, sessionManagerId? }` | clear an agent's ended turn (the inbox's "Finished its turn" row): the desktop window's own read, so it leaves every window and stays gone after a reload; it changes no terminal |
| `process:set-attention` `{ processId, clear \| ignored, sessionManagerId? }` | clear the ask a terminal waits on (named by its id), or ignore the terminal until it is turned back on: the desktop window's own act, kept by the session server; it answers nothing and changes no terminal |
| `screen:input` `{ processId, data, force? }` | W5: keys into an **agent's** terminal (§3.6) |
| `screen:resume` `{ processId }` | continues a program Ctrl+Z stopped (`process.resume`); the watch's state said `suspended` |
| `msg:send` `{ processId, text, force? }` | W5: the compose box, typed into an **agent's** terminal when it is ready (§3.6) |

**terminal** (Full terminal, W5) — type into plain shells too:

| Type | Rule |
| --- | --- |
| `screen:inputAny` `{ processId, data, force? }` | keys into any terminal the device may type into, plain shells included (§3.6) |
| `prompt:answer` `{ promptId, values? \| choices? \| cancel?, sessionManagerId? }` | answer a PowerShell console command's prompt (`Read-Host`, `PromptForChoice`, `-Confirm`) — typing into that shell by another road. The session server refuses (`verification-required`) an answer that is a secret (a masked field, `Get-Credential`): that one goes through `/api/prompt/answer` with a fresh WebAuthn assertion. First answer wins; a later one is refused `answered` with `on` (`desktop` / `web`) |
| `shell:list` `{ sessionManagerId? }` | the Windows shells a WSL host can open (docs/features/windows-shells.md), offered beside "New terminal here" |
| `process:spawnInProject` `{ project, shell?, sessionManagerId? }` | "New terminal here": the user's shell (or, with `shell`, one of the host's `shell:list` names) started in a project's folder on its host (§3.6). A new shell is as much power as typing into any shell, so it is this scope's and no other's |

**agents** ("Start agents") — start an agent in a project, and change the order in which waiting work starts:

| Type | Rule |
| --- | --- |
| `backlog:add` `{ project, agent?, prompt?, priority?, sessionManagerId? }` | queue a claude or agy session in a project on its host (the host's route id as `sessionManagerId`), which that host's session server starts in a terminal of its own when it has room (docs/design/backlog/DESIGN.md). `project` must be a project KEY (`<kind>:…`, as `project:list` gave it) — never a path, which the session server would record as a new project, nor a name; `cwd`, `desktop`, `estimate` and `source` are refused. No prompt opens the agent at its own prompt. The phone sends `priority: urgent` for "Start now if there's room" and `normal` for "Add to queue". Every other `backlog:*` write is on no list |
| `plan:move` `{ hostKey, id, beforeId \| position, priority?, order }`, or to undo `{ hostKey, id, priority, rank, from: { priority, rank } }` | move an item of a host's backlog, looked at first with `plan:backlog`, or put it back with what that move answered. Any other field is refused. The host refuses a move whose `order` is no longer the line's, and an undo whose item is no longer where the move put it. `backlog:reorder` itself is on no list |

**files** ("Transfer files") — put a file on a terminal's host, save one from it (DESIGN.md, "Files"). Every reply
goes to the asking socket only:

| Type | Rule |
| --- | --- |
| `files:uploadBegin` `{ name, size, sessionManagerId? }` | opens an upload of `size` bytes on the host, refused (`disk-full`) when its disk has no room; answers `{ uploadId, chunkBytes }` |
| `files:uploadChunk` `{ uploadId, offset, data, sessionManagerId? }` | the next ≤ 192 KB (base64), at exactly the offset received so far |
| `files:uploadStatus` `{ uploadId, sessionManagerId? }` | answers `{ received }`: where to go on after a lost connection |
| `files:uploadEnd` `{ uploadId, sessionManagerId? }` | answers `{ path, insert, name, bytes }`; the device types `insert` with `screen:input` / `screen:inputAny`, judged like any key |
| `files:uploadAbort` `{ uploadId, sessionManagerId? }` | gives the upload up; the host removes what arrived, the finished file included |
| `files:download` `{ path, processId?, offset?, sessionManagerId? }` | a ≤ 1 MB slice `{ path, name, mimeType, offset, size, totalSize, data }` of a file of at most 50 MB; with `processId` a printed path is resolved by the host first, and the reply's `path` names the file for later slices |

`process:input` itself is never a device's: the gate cannot tell an agent from a plain shell by type, so a device
types only through the `screen:*` / `msg:send` types above, which the session server holds to its device rules.

**never** — whatever the scope: secrets (`secret:*`), SSH credentials (`auth:*`), files (`file:*`, `filetree:*`,
`transfer:*`, `view:*`), settings (`ui:pref:*`, `profile:*`, `config:*` other than trace), plugins (`plugins:*`,
`plugin:*`), spawning (`process:spawn`, `sm:connect`, `sm:exec`, `createSession`, `workspace:*`, agent creates),
desktop shutdown and every other layout write (`desktop:*` except `desktop:list`), server replace
(`connection:replaceServer` and every `connection:*`), and everything not listed above.

### 3.2 What a device is sent, and nothing else

Outbound is an allowlist (`DeviceGate.MaySend`), applied to every frame before it reaches any device socket:

- the replies to what a device may ask: `<type>:result`, `<type>:error` and `<type>:progress` for every type in
  §3.1, the generic `error` and `rpc:progress`, and `desktop:listed` (the legacy name `desktop:list` answers with);
- the pushes of §3.5.

A terminal view's frames (`screen:watch:result` / `:error`, `screen:event`) are the exception to "a push is a
broadcast": the hub sends each to the one socket that holds the watch (§3.6).

Everything else is dropped: terminal output (`process:output`, `sm:*` other than `sm:daemon-stopped`), credential prompts (`auth:*`), `secret:*`,
`dialog:*`, `webdevice:*`, `remote:*`, file-tree events, and replies to requests no device may make.

### 3.3 Routing: which host a read goes to

A device never sends `sm:connect` (the gate refuses it), so it has no session manager id of its own. It does not
need one: every observe read (`post:*`, `notice:*`, `surface:*`, `project:list`, `process:listActivity`,
`process:preview`, `process:look`) is routed by the request's `sessionManagerId` when it names one this backend
knows, and **to this computer's session server when it names none** (`SessionManagerBridgeResolver.RouteFor`).
So a phone with no desktop window open sends `post:list {}` and gets this computer's posts. The web host reaches
that daemon over its own local bridge, which it opens at start (the daemon is started if it is not running —
the same bootstrap the desktop window uses).

A `sessionManagerId` a phone learned from a push is harmless — one this backend did not register routes to the
local daemon, which answers for what it holds and nothing else. A device never sees `sm:connected`: the web host
connects no session manager for it, and another window's connects happen in that window's own backend.

#### 3.3.1 Remote hosts (view-only, attach-only)

The web host also shows the user's **WSL and SSH hosts** — the ones the computer already uses — without ever
changing one. `RemoteHostWatch` (`src/BeagleTerm/App/RemoteAccess/`) reads them from the four
sources under "Which hosts" (one per connection key, in that order, at most 16; this computer and transports
with no session server are skipped) and re-reads the list every 5 minutes.

**Attach, never set up.** Before its router exists, the web host restricts its process's remote bridge managers to
`RemoteConnectPolicy.AttachOnly` (a one-way latch, `WebHost.RestrictRemoteConnects`), and the watch refuses any
manager that is not attach-only. The policy is the transport layer's (`RemoteConnectionBase`): an attach-only
connect makes one read-only probe and attaches to a daemon that is **already running for this instance** — it
never deploys, never starts or restarts a daemon, never takes the deploy lock, never asks a replace-server
question, never removes a stale socket, and never prompts for a credential (an SSH key that wants a passphrase
fails as a sign-in). A stopped WSL distro is not booted to look. A device naming a host in `desktop:list {host}`
gets that host only if the watch already holds its bridge; otherwise the read fails, it never connects.

**Route ids.** Each host is addressed by `host:<connection key>` (e.g. `host:me@box:22`, `host:Ubuntu`). A device
sends the observe reads and respond answers of §3.1 with `sessionManagerId: "host:…"` and they go to that host's
daemon; the same types, judged by the same scopes. The route id is never a session manager on the daemon, and a
request that names no host still goes to this computer.

| Ask | Returns |
| --- | --- |
| `hosts:list {}` (observe) | `{ hosts: [{ sessionManagerId, connectionKey, hostLabel, computerName, state, why, setup }], scan: { state, candidates, unread } }` |

**Which hosts.** The ones the desktop window shows: first the hosts this computer's desktops run work on (the
local daemon's `desktop.list` — each process's and attachment's recorded source URI, the record the window keys
its host rows by), then recent connections and saved profiles from the GUI's store, then the hosts with desktops of
their own that the window remembers there (`RememberedHosts`). The desktop window alone writes that last list: a host
that answers a listing with desktops is on it, one that answers with none is dropped, and one that could not be asked
stays as it was. Clearing Recent empties it, and deleting a host's last profile (an SSH-config import that drops the
profile too) removes that host from it; one still under Recent is watched from there until it leaves Recent. A removed host is not written back while the window is still connected to it, only after
the user connects to it or opens something on it again ([states](../../states/remembered-host.md)). `scan.state` is `pending`
(not read yet), `done` or `failed` (could not be read at all); `scan.candidates` is how many hosts it named and
`scan.unread` names a source that could not be read (`desktops`). So an empty `hosts` with `done` and
`candidates: 0` means the user has no remote hosts, and never "not looked yet". `hosts:changed` carries the same
`scan`. The web host's log has one `[RemoteHostWatch]` line for the candidate list (connection keys only) whenever
it changes, including an empty one, and one per attach outcome.

`state` is `connecting`, `online` or `offline`; `why` (offline only) is `not-running` (no daemon serving — open
BeagleTerm on the computer and connect), `sign-in` (credentials need a prompt), `too-old` (the daemon predates
remote windows), `needs-setup` (the host answers and lacks something the session server needs; `setup` is the
sentence that says what, with the command that fixes it) or `unreachable`. No address beyond the connection key and no credential is ever in it.

**As the user's remote window.** Before declaring anything, the watch asks `server.capabilities` and requires the
`window.remote` feature: an older daemon would take the relay for the user's LOCAL window, so it stays offline as
`too-old`. Then the web host declares itself a remote window there (`window: true, remote: true`) and subscribes to
surfaces, posts and projects, exactly as on this computer (§3.4); a remote window still cannot do what needs the
computer. The secrets vault is never lent to a host the web host attaches to.

**Reconnect.** A failed attach retries after 5 s, doubling to a 5-minute cap (`too-old` waits the cap). When an
attached host's bridge goes, its route is retired and it is pushed as offline; the phone drops that host's rows
and shows "open BeagleTerm on your computer to connect". Remote desktop places (which desktop shows a remote
terminal) are not listed yet.

### 3.4 Current state on connect

On every (re)connect a device asks for the state it shows; each of these also (re)subscribes this backend:

| Ask | Returns |
| --- | --- |
| `post:list {}` | every open post (notices and agent questions), then `post:changed` / `post:removed` (§3.5) |
| `surface:list {}` | every pinned surface (agent questions, plans, notes), then `surface:changed` / `surface:removed` |
| `process:listActivity {}` (`{ needsInput: true }` for only what waits on the user) | `{ processes: [{ processId, sessionManagerId, name, state, phase, startedAt, lastOutputAt, evidence, background, tags, readonly, ended, badges, programStatus, agent, title, mail, status, outcome, project, folder, pane }], daemonInstanceId }` |
| `project:list {}` | the host's projects, then `project:changed` / `project:removed` |

The web host also makes itself a (remote) window on the daemon and subscribes to surfaces, posts and projects as
soon as it starts (`MessageRouter.AnnounceRemoteWindowAsync`), so the daemon replays every terminal's current
activity to it as `process:activity` within one activity tick (about a second), and pushes changes from then on,
whether or not any phone has asked yet. `process:listActivity` is what makes the first screen right without waiting
for that tick.

A listing row describes its terminal as fully as a push does: `agent` (null for a plain shell), `title`, and `outcome
{ at, said, kind }` — the agent's ended turn nobody has read yet (`kind` is `asked` or `finished`), null otherwise. It
also carries `project { key, name, branch }`, the project the terminal was started in (its launch folder, resolved by the
daemon's project registry; null when the folder belongs to none) and the branch that checkout is on (`detached` for a
detached HEAD, null outside a repository); `folder`, for a terminal in no project, a short label of its launch folder
(its last two segments, or relative to the home directory: `scratch/notes`, `~/notes`, `~`), never a full path; and
`pane` (`%3`) when it is a tmux pane. A phone card leads with these (DESIGN.md, "Mobile UI › Cards"); the daemon
decides them so no client reads a path to make its own. A listing used to omit `agent`, `title` and
`outcome` — only pushes carried them, and only on a change — so a phone that had just connected could not tell an idle
agent from an idle shell and listed only the terminals that were working or waiting.

### 3.5 Pushes a device is guaranteed

Sent to every connected device socket (all devices share one router in v1; a push is a broadcast):

| Push | When |
| --- | --- |
| `process:activity` `{ processId, sessionManagerId, state, phase, agent, title, status, badges, background, outcome?, … }` | a terminal's activity changes (needs-input / working / idle / …), and once for each terminal when this backend first becomes a window; `state: "unknown"` when it is gone |
| `process:exited` `{ processId, exitCode }` | a terminal this backend relayed ended (`process:activity` with `state: "unknown"` says the same for every terminal) |
| `sm:daemon-stopped` `{ sessionManagerId, reason }` | this computer's session server announced it is stopping |
| `post:changed` `{ post }` / `post:removed` `{ ids, reason }` | a post is created, answered, read, dismissed or closed / withdrawn |
| `notice:changed` / `notice:removed` | the same, under the old name, once a device has sent `notice:list` (prefer `post:*`) |
| `surface:changed` / `surface:removed`, `surface:archived` / `surface:archiveRemoved` | an agent's question or note appears, changes, is answered or closes |
| `project:changed` / `project:removed` | the project list changes |
| `desktop:changed` | a desktop on this computer was renamed, added or closed (names and processes only) |
| `config:trace` | the reply to `config:trace:subscribe` |
| `backlog:changed` `{ item }` / `backlog:removed` `{ id }` / `backlog:state` | a host's backlog changed, once the web host has listed it (`backlog:list`) |
| `proof:changed` `{ proof }` | what a finished backlog item shows for itself changed; its files are read with `proof:read`, by kind |
| `hosts:changed` `{ hosts }` | a remote host came online, went offline, or the watched list changed (the whole list, as `hosts:list` answers it; §3.3.1) |
| `screen:event` `{ watchId, event }` | W5: a watched terminal's screen changed — to the socket that holds the watch only (§3.6) |

**From a remote host** (§3.3.1): every push above that a remote host's daemon sends (`process:activity`,
`post:*`, `notice:*`, `surface:*`, `project:*`, `backlog:*`) carries `sessionId: "host:<connection key>"`, the host's route id.
Its own `sessionManagerId` (the daemon's id for the terminal's manager) may ride beside it; attribute a push by
the route id, and route any request about it (an answer, a preview) with `sessionManagerId` set to that route id.
A push naming a route id the device does not show as online is stale and is ignored.

And on the socket itself: close `4403` when the device is revoked (from Settings, or by the sweep within 30 s of a
revocation written elsewhere), `4401` when its session ends or expires, `1001` when the host stops.

### 3.6 Terminal view and input (W5)

**Watching.** `screen:watch { processId, sessionManagerId? }` → `screen:watch:result { watchId, processId,
sessionManagerId, intervalMs, daemonInstanceId }`, then `screen:event { watchId, event }` pushes, where `event` is
one line of the daemon's `process.watch` stream with `styles: true` (docs/features/term-watch.md): a `snapshot`
(`cols`, `rows`, `lines`, `runs`, `cursor`, `alt`), then `delta`s of changed rows, `state` changes and a final
`exit`. The screen is the daemon's redacted `PtyScreen`. A watch is read-only by construction: it never attaches,
claims or resizes the terminal and never touches flow control — **a phone never changes a desktop terminal's
cols×rows**; it draws the desktop's own geometry and scales it. `screen:unwatch { watchId }` ends one.

- Routed like every read (§3.3): by `sessionManagerId`, else this computer's daemon. For a terminal on one of the
  user's WSL/SSH hosts the phone names that host's route id (`host:<connection key>`, §3.3.1 — the `sessionId` its
  pushes carry), so the watch and any typing go to the daemon that owns it, over the attach-only bridge
  `RemoteHostWatch` holds. A remote daemon's own questions (`beagle-` surfaces: consent, overuse) stay unanswerable
  from a phone, as on this computer.
- Bounds: **4 watches per device** at the web host (a fifth is refused `{ code: "limit" }`); 64 per window
  connection and 256 per daemon at the session server. A watch needs a `correlationId` (the hub follows the reply
  to its socket). A device may unwatch only its own. A socket that closes takes its watches with it (the hub sends
  `screen:unwatch` for each); a reconnecting phone watches again.

**Typing.** A daemon must declare `input.device` in `server.capabilities` before the GUI relays a phone's typing to
it: an older one (a remote host not yet upgraded) would ignore the flag and apply a remote window's W1 rules, which
allow plain shells and password prompts. Typing there is refused `{ code: "too-old" }`; watching still works.

Every typing request goes to the session server with `device: true`, and the session server decides
(`InputPolicy.RemoteUserKeys` / `RemoteFullTerminalKeys`, `DeviceMessage`) — the web host only checks the
type against the scope:

| Request | Daemon call | Allowed into |
| --- | --- | --- |
| `screen:input { processId, data (base64), force? }` (respond) | `process.input { device: true }` | an agent's terminal (`DetectedAgent`) |
| `screen:inputAny { …, atPrompt? }` (terminal) | `process.input { device: true, fullTerminal: true, atPrompt? }` | any terminal; with `atPrompt`, only a shell proven to be at its prompt (`ShellPromptProbe`) |
| `msg:send { processId, text, force? }` (respond) | `msg.send { mode: "typed", interrupt: true, device: true }` | an agent's terminal; typed now as the user's own words (no `[from …]` header), whatever the agent is doing — a terminal is never queued by BeagleTerm, a busy TUI queues the line itself — its Enter confirmed; refused beside an unsent line at the computer |

Refused, with `<type>:error { error, code, … }` (the session server's words; `code` is its reason):

| `code` | When |
| --- | --- |
| `not-an-agent` | a plain shell, without Full terminal |
| `secret-prompt` | the cursor row is a password, passphrase, PIN, OTP or token prompt — never typed into from a phone, Full terminal or not |
| `draft-present` | someone has an unsent line in that terminal at the computer: nothing is written, not even Esc or ^C (either would clear it) |
| `held` (+ `holderClientId`) | another window holds the terminal; resending with `force: <holderClientId>` types the keys there, visibly, and the window keeps it ("Type anyway") |
| `question`, `not-at-prompt` | `atPrompt` only: the terminal asks something, or its shell is not (provably) at its prompt |
| `cannot-check` | `atPrompt` only: the owning daemon does not declare `input.atPrompt` and would type the line into whatever is there |
| `too-old` | the owning daemon does not declare `input.device` |
| `exited`, `read-only`, `forbidden`, `limit` | as named |

**New terminal here.** `process:spawnInProject { project, sessionManagerId? }` (terminal scope) →
`process.spawnInProject { project }` on the host it is routed to → `{ processId, sessionManagerId, name }`. The device
names only a project KEY (as `project:list` / a listing row's `project.key` gave it, ≤ 2048 chars): the daemon picks the
folder from its own record of the project (the most recently active checkout that exists, else its folder or main
root) and the program (the user's default shell), so no client names a path or a command. The terminal starts unheld
in the host's first live session manager: no client's disconnect ends it, and the desktop window's dock lists it as
unplaced until a desktop shows it. The phone then opens it like any other terminal (watch, and type with Full
terminal). "Run a command" is this request and then a line typed there with `atPrompt`: the command is never part of the request, so one
whose answer was lost has run nothing (`docs/states/phone-run-command.md`). Refused with `code`:

| `code` | When |
| --- | --- |
| `scope` | the device lacks the Full terminal scope (the web host's gate; nothing reaches the daemon) |
| `bad-request` | no `project` |
| `no-folder` | the daemon knows no folder for that key that exists on its host |
| `no-session` | the host has no live session manager to start it in — the BeagleTerm window has not connected to it |
| `spawn-failed` | the shell did not start |

`msg:send:result` is `{ processId, messageId, status: "delivered"|"queued"|"failed", reason, state, submitted,
queued, holderClientId }`: `queued` means it waits for the agent's prompt (up to the daemon's when-ready timeout);
`delivered` with `reason: "not-submitted"` means the line went in but its Enter did not take. A mailbox `msg:send`
from a device is refused (`bad-mode`): a phone has no mailbox to read an answer from.

**Full terminal** on or off: the approval card's box (`webdevice:answer { id, allow, fullTerminal }`), or
`remote:setFullTerminal { deviceId, enabled }` in Settings (§4). The device row is the record; a running host gives
the device's open sockets the new scopes at once (`web.sock` `device.rescope`), and its 30 s sweep re-reads every
live device's scopes in case a write was missed.

## 4. The desktop side (for reference; W4 does not call these)

Settings → Remote access, over the desktop window's own transport. Each request is answered with
`<type>:result` (the payload below) or `<type>:error` (`{ error }`, in words the page can show), as `rpc.ts`
expects. `status` is `{ tailscale: { state: "missing"|"stopped"|"running", dnsName, serving, unanswered, url }, host: { running,
port, url }, pages: { state: "on"|"off"|"closed"|"broken"|"taken"|"unknown", serving, port, open, more, lost } }`. `open` are the HTTPS ports pages have, `more` those that turning it on would add, `lost` those a page may still be given although something else uses them now (turning it on leaves them out). `pages` is null until the app itself is published. `unanswered` is true when the app is published and no web host runs, so phones get an error there.

| Request | `:result` payload | |
| --- | --- | --- |
| `remote:status` | status | reads `tailscale status --json` and `web.json`; changes nothing |
| `remote:start` | status | starts `beagle-web` (allowed host: the tailscale name with `:8443`, when there is one) |
| `remote:serve` | status | runs `tailscale serve --bg --https=8443 http://127.0.0.1:<port>` — only on this click, and only when port 8443 of the tailnet address is free or already ours: it never replaces another share |
| `remote:pagesOn` | status | paired phones may open this computer's localhost pages: starts the web host again with its pages, then runs `tailscale serve --bg --https=<port> http://127.0.0.1:<pages port>` for each free one of 8444 to 8447, and is refused when none is — only on this click. With the pages on it adds the free ones, without a new start |
| `remote:pagesOff` | status | `tailscale serve --https=8444 off`, only when that share is ours; then the web host starts again without the pages |
| `remote:pairCode` | `{ code, url, expiresAt }` | the QR is drawn from `url`; the code is in its fragment |
| `remote:devices` | `{ devices: [{ id, label, fingerprint, scopes, createdAt, lastSeenAt, connected }] }` | active devices only |
| `remote:revoke` `{ deviceId }` | the `remote:devices` payload | cuts that device's sockets at once (`web.sock`); with no host running, the row is revoked directly |
| `webdevice:pending` | `{ requests: [{ id, label, fingerprint, expiresAt }] }` | approval cards |
| `remote:setFullTerminal` `{ deviceId, enabled }` | the `remote:devices` payload | W5: the device's `terminal` scope on or off; its open sockets take it at once |
| `webdevice:answer` `{ id, allow, fullTerminal?, approve? }` | `{ answered: true }` | `fullTerminal` / `approve` (with an allow only): grant the `terminal` / `approve` scope |
| `remote:setApprove` `{ deviceId, enabled }` | the `remote:devices` payload | the device's `approve` scope on or off; the web host re-reads it on every consent request |
| (push) `webdevice:changed` | `{ requests: [...] }` | the open approval cards |
| `remote:testPush` `{ deviceId }` | the `remote:devices` payload plus `test: { ok, message }` | W6: the running host pushes that device now (`web.sock` `push.test`) |

Web hosts on other computers (DESIGN.md, "Pairing from another computer"), asked through the session server each
registered with:

| Request | `:result` payload | |
| --- | --- | --- |
| `remote:hostWebHosts` | `{ hosts: [{ connectionKey, hostLabel, webHosts: [{ id, origin }] }] }` | every attached computer's registered web hosts; one that cannot say is left out |
| `remote:hostPairCode` `{ connectionKey, webHostId }` | `{ code, url, expiresAt }` | as `remote:pairCode`, from that web host |
| `remote:hostDevices` `{ connectionKey, webHostId }` | `{ devices: [{ id, label, fingerprint, scopes, createdAt, lastSeenAt, connected }] }` | |
| `remote:hostRevoke` `{ connectionKey, webHostId, deviceId }` | the `remote:hostDevices` payload | revoked by that web host, its sockets closed at once |
| `remote:hostSetScope` `{ connectionKey, webHostId, deviceId, scope, enabled }` | the `remote:hostDevices` payload | `scope` is `terminal` (Full terminal), `agents` (Start agents) or `approve`; written by that web host, the device's open sockets rescoped at once. Not on web.sock |

`webdevice:pending` / `webdevice:changed` requests also carry `connectionKey` and `hostLabel` (null for this
computer), and `webdevice:answer` takes the request's `connectionKey`.

`remote:devices` rows also carry `push` (`subscribed` / `failing` / `none`), `pushLastOkAt` and `pushLastStatus`, and
`webauthn` (bool: the phone registered its Face ID / fingerprint).

`BEAGLE_TAILSCALE` names the tailscale executable (tests point it at a fake; nothing in the test suite runs the
real one), and `BEAGLE_WEB_PORT` the port a started host binds (default 5290).

## 5. Rate limits and bounds

- Pairing: 5 `POST /api/pair` per minute per peer (the `X-Forwarded-For` tailscale sets, else the socket
  address), 30 per minute overall. 8 unexpired codes at most; 4 pairings waiting at most.
- Challenge: 30 per minute per device; 4 open nonces per device.
- Sockets: 3 per device. Sessions: 5 per device (the oldest is dropped), each 12 h.
- Terminal views: 4 per device (web host), 64 per window connection, 256 per daemon (session server).
- Connections: 256 to the app's listener, 128 of them WebSockets; 64 to the one for localhost pages, 16 of them WebSockets.
- Localhost pages: as many per phone as there are addresses (4), 16 per host. A ticket works once, for 60 s; a page closes after 15 min without a request and after 8 h.
- Devices: 20 active. A revoked or expired device row is deleted 30 days later.
- Push subscriptions: one per device, deleted with the device (revoke, expiry) and on a 404/410 from the push service.
- WebAuthn: one credential per device (`web_device_credentials`, migration 18), deleted with the device. Open challenges
  (registration and consent): 4 per device, 1024 in all; 30 a minute per device. Registration 120 s, consent 60 s.
- Never logged: codes, cookies, nonces, signatures, pairing ids, push endpoints, push keys, VAPID keys, WebAuthn
  challenges, credential ids, user handles and assertions. Logs carry the device id (and, for an approval, the consent
  id and the decision) only.

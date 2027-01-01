# HTTP client

A Postman-style panel for one request at a time: an editable request beside its last response,
with history, collections, environments and stored secrets. The panel picks an environment but
does not edit one: `environments.json` is written by hand (below). It is a widget panel
(`httpRequest`) bound to a session, and every request it makes goes out from that session's host.

**It never takes over curl or wget.** A `curl` or `wget` typed in the input bar, sent with
`bctl exec`, run in a PTY or in your own shell runs the real program, exactly as it would
without BeagleTerm. Nothing in `sm.exec`, the bash transpiler, PTY routing or `bctl exec`
knows about HTTP (`TypedCurlRunsTheRealProgramTests` pins that, and an integration test checks
that a typed curl reaches a loopback server with curl's own User-Agent). You open the panel on
purpose.

## Opening it: `bctl http`

    bctl http -X POST https://api.example/x -H 'A: b' -d '{}'   # curl's arguments
    bctl http curl -sS 'https://api.example/x' -H 'A: b'          # import a pasted curl command
    bctl http wget --header='A: b' https://api.example/x          # ... or a wget one
    bctl http --send https://api.example/x                        # send, then open with the response
    bctl http --send --json https://api.example/x                 # send, print JSON, open nothing

Without `--send`, bctl prints the daemon's reply as JSON.

Run from any terminal - local, WSL or SSH - it opens the panel on the desktop holding that terminal
(else the active one; `--desktop` chooses), bound to that terminal's session, filled in and **not
sent**. `--send` sends it from that host first. `--send --json` prints `{request, response,
exitCode, panel}` and opens nothing (`--open` opens it as well). With `--send` the exit status is curl's
exit code for the same outcome. `--env NAME` substitutes a saved environment of that host.

bctl parses nothing. Its own flags come first (and `--send`/`--json`/`--pretty`/`--open` may
also come last, where curl's `--json`, which always takes a value, cannot be meant); `--` ends them.
Everything else is sent verbatim, with the terminal's `callerToken`, as `http.request {args}` to
the host's own daemon. The daemon parses it (`HttpCommandLine.ParseArgs`), sends it if asked, and
asks the window to open the panel beside the caller through the window relay (`window.callRequested`
`panel http`, the same path as `bctl editor open`). Without a window: `no-window`, unless
the request was only being sent, in which case the reply carries the response and
`panel: {opened: false, reason}`.

MCP: `http_request` takes `args` (curl's arguments as an array, or `["curl", ...]` /
`["wget", ...]`) or `url`, `method`, `headers`, `body`; `send: true` returns the response and
opens nothing unless `open: true`.

### What the importer takes

curl: the URL (also `--url`), `-X`, `-H`, `-d`, `--data-raw`, `--data-binary`, `--data-urlencode`
(repeated values joined with `&`), `--json`, `-F` and `--form-string` (text fields only), `-u`,
`--oauth2-bearer`, `-A`, `-e`, `-b` (`name=value`), `-L`, `-k`, `-I`, `-G`, `-g`, `--compressed`,
`-m`, `-f`, silent and verbose flags. Output flags (`-o`, `-O`, `-w`, `-D`, `-#`, `-N`,
`--create-dirs`) are accepted and ignored: the panel shows the response. A URL is taken literally;
the panel never globs.

wget: the URL, `--method`, `--header`, `--body-data`/`--post-data`, `--user`/`--password` (also
`--http-user`/`--http-password`), `--user-agent` (`-U`), `--referer`, `--timeout` (`-T`), `--max-redirect`,
`--no-check-certificate`; `-q`, `-S`, `--no-verbose` and `-O` are accepted and ignored. As with wget itself, redirects are
followed unless `--max-redirect=0`.

Refused, with the reason: an unknown option, `@file` data or headers, file form fields, curl's upload
(`-T`), more than one URL, shell syntax in a pasted line, a recursive wget.

## The panel

The request side: method and URL, query-parameter and header tables, a body (raw, JSON,
form-urlencoded or multipart text fields), auth (bearer, basic or API key), options (`-k`, `-L`,
`--compressed`, `-f`, timeout), Send and Cancel. The response side: status, time, size, headers,
and the body as collapsible JSON or raw text, with Copy body. `-k` is a warning on both sides.

Copy as curl is formatted by the daemon (`CurlFormatter`) and round-trips through the importer. It
redacts credentials (the same rule as [below](#typed-credentials-are-not-persisted)) unless *include
credentials* is ticked.

The panel's binding persists the request **definition** only. A reload restores it and never
re-sends it: the refill is a local `http:restore` that never reaches the wire.

## Cookies

A request carries only the cookies its caller gave it (a `Cookie` header, `-b`). Nothing is kept from
one request to the next, whoever sends it: a cookie a response sets is shown in its headers, and to use
it you add it to the next request. While one request follows redirects, a cookie set on the way goes
with the later hops it is meant for, beside the typed ones, and is dropped when the request ends. The
PowerShell API functions send through the same service and behave the same.

## Typed credentials are not persisted

When a panel is recorded with its desktop (`desktop.recordAttachment`, in the daemon's
`DesktopRpcHandler` and the GUI's `LayoutHandler` alike) and when a collection is saved
(`HttpClientStore.SaveCollection`), `HttpCredentials.ForPersistence` blanks:

- every value whose name says that it is a credential (it holds `token`, `key`, `secret`, `password`,
  `signature`, `auth` and the like): a header, a query parameter in the table or in the URL, a form
  field, a pair of a URL-encoded body, a property of a JSON body and what is inside it;
- the `Cookie` and `Set-Cookie` headers, and the header an API-key auth names;
- the basic-auth password, the bearer token and the API key value (and typed values left in an
  auth type that is not selected);
- a password in the URL's userinfo (`https://user:pw@host`).

Free text in a body, the path of a URL and a value under a name that says nothing are kept: a saved
request must still be the request. Use `{{secret:NAME}}` for a secret that stands there.

A blanked field gets `redacted: true` and its name goes into `redactedFields`; a restored panel
marks the fields and says which to re-enter. A value made only of `{{secret:NAME}}` /
`{{var}}` references (with an optional scheme word such as `Bearer`) is kept verbatim. A collection
save that blanked anything answers `redacted: [...]` and the panel says so; a save containing a
held secret's VALUE is still refused. A panel's live state keeps what the user typed until they
leave; only what is written down is blanked.

A variable of an [environment](#history-collections-environments) follows the same rule.

## History, collections, environments

History is the host's, in memory, 200 entries at most. Its list shows a URL without the credentials in
it. One entry comes with its request; typed credentials are in it only when asked for
(`includeCredentials`, what opening from history uses). A terminal (the caller rule of
`secret.credential`) gets names only, in the list and in an entry: every header, query, field and body
value is withheld, and references are kept.

Collections and environments are files on
the session's host: `collections.json` and `environments.json` under `<data dir>/http-client/`
(`BeagleTermPaths.HttpClientDirectory`), each `{ "version": 1, "items": [...] }`, written to a temp
file and renamed into place. Limits: 4 MB per file, 100 collections of 500 requests, 50
environments of 500 variables. A file that cannot be read is reported, and the next save moves it
aside as `<name>.bad-<stamp>`.

A variable holds a typed credential when its name says so, or when its value is a URL with a password
or with a query parameter named like one. `http.environments.save` writes it blank and marked
(`redacted: true`) and answers `redacted: [...]` with the names; a request that needs it then fails and
says to store the value as a BeagleTerm secret and set the variable to `{{secret:NAME}}`. Values that
stand in `environments.json` already, written by hand or by an earlier version, stay there and keep
working, and a response that sends one back is masked. `http.environments.list` gives the window every
value but those, and a terminal names and references only; what is left out is blank and marked, and
keeps its saved value when it is saved back that way. Saving it under another name, or in another
environment, is refused, because its value would be lost. The panel names the variables to move into a
secret when their environment is picked, and reads the file again on each pick.

Environments substitute `{{var}}`. `{{secret:NAME}}` names a BeagleTerm secret; the host resolves
it at send time, and its value is never written to a file, sent to the frontend or logged. A response
that sends the value back is masked, also where it stands in the base64 of a Basic sign-in.

## RPCs

`http.request` (parse + send and/or open, for `bctl http` / MCP), `http.send`,
`http.history`, `http.parse`, `http.format`, `http.collections.*`, `http.environments.*`. Cancel
aborts `http.send` through `$/cancelRequest`. The window relays its panel's `http:*` messages to
the session's host.

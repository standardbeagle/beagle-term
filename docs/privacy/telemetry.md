# Usage statistics and feedback

**Not in v1.2.0-beta.2.** Usage statistics are off, absent from Settings and never collected, stored or sent.
BeagleTerm doesn't ask about them or use your saved answer from an earlier build, and this page describes how
they'd work if enabled later. Feedback requires a GitHub issue you submit because BeagleTerm's feedback service
isn't running.

When usage statistics are enabled in a release, BeagleTerm can send a small daily summary of how it is used.
Usage statistics stay **off until you say yes**, and feedback is sent only when you submit it. This page lists every field that can be sent. The machine-readable version of
the same list is [`telemetry-schema.v1.json`](telemetry-schema.v1.json). The app checks every payload
against that file before sending. The collector ([`services/telemetry-collector`](../../services/telemetry-collector))
checks every request against it too, and refuses any field, value or string the file does not allow.

## Your choices

- **When BeagleTerm asks.** After you finish your first task, a card in the corner of the window asks *Help
  improve BeagleTerm?* Your first task is a command you started that finishes without an error, or a
  terminal you started that ends. Work started by an agent does not count towards it. The card lists what is
  and is not sent. **See exactly what would be sent** shows today's summary, built by the same code that
  sends it. Then you pick **Allow** or **No thanks**, or close the card with the **X**. Until then, no usage
  statistics are sent, and the counts for this preview are held in memory only. Apart from an empty file
  named `first-task` in the instance's data directory, nothing about usage is stored on disk.
- **Closing with the X.** The **X** closes the question without an answer. Usage statistics stay off. After
  you close the question, BeagleTerm does not count or send usage statistics or make an install id unless
  you turn usage statistics on. In `state.json` it records only that you closed the question. It does not
  ask again, even after a restart or a later major version. You can still turn usage statistics on in
  *Settings › Privacy › Usage statistics*.
- **"No" is remembered.** You are not asked again unless both of these are true: a later *major* version
  is installed, and the set of collected fields has changed since you said no. Even then you are asked
  only once.
- **Change it any time** in *Settings › Privacy › Usage statistics*. The same page shows the preview, the
  log of everything sent from this computer, **Reset id**, and **Delete my data**.
- **The environment always wins.** If `BEAGLE_TELEMETRY=off` (also `0`, `false` or `no`) or
  `DO_NOT_TRACK=1` is set, nothing is collected, sent or asked, even after an earlier yes.
- **Development builds never collect.** This covers debug builds, unstamped builds (version 1.0.0), any
  named instance (`BEAGLETERM_INSTANCE`, which includes the dev and E2E backends), CI (`CI`,
  `GITHUB_ACTIONS` and similar) and test hosts. `BEAGLE_TELEMETRY=dry-run` runs the whole consent flow
  in such a build, for testing, but never touches the network.

## What is never sent

- Commands, terminal output, prompts or anything an agent wrote.
- File names, folder names, paths, repository names.
- Host names, user names, e-mail addresses, environment variable values.
- Exception messages. Only the exception's type and the names of BeagleTerm's own functions are sent.
- Your IP address. The collector does not store it. Cloudflare carries the request to the collector and
  sees the address in transit, like any web request.
- Anything that identifies you. The summary carries a random install id, made the moment you say yes and
  replaced every 90 days. You can reset it in Settings, and it is never derived from the machine or from
  you.

## The daily summary (`POST /v1/batch`)

A summary covers one day. It is sent the next day, once, in the background, with a 10-second timeout.
A send that fails is tried at most three times, one hour apart, and is then dropped. Counts are sent as
ranges, never as exact numbers: `1`, `2-4`, `5-9`, `10-24`, `25-99` or `100+`. Something that did not
happen is left out.

| Field | Values | Meaning |
|---|---|---|
| `schema` | `1` | Format version. |
| `installId` | 32 random hex digits | The random install id. It is not tied to you or your machine, it is replaced every 90 days, and you can reset it. |
| `day` | `YYYY-MM-DD` | The day the summary covers, in local time. |
| `app.version` | e.g. `1.4.2`, `1.5.0-beta.3` | The BeagleTerm version, with any build hash removed. |
| `app.channel` | `stable`, `beta`, `dev` | Release or pre-release. |
| `app.install` | `installer`, `portable`, `package`, `source` | How this copy was installed. |
| `app.os` | `windows`, `linux`, `macos`, `other` | OS family. |
| `app.osVersion` | `windows-10`, `windows-11`, `linux-<kernel major>`, `macos-<major>` | Major version only, never the build or the distribution. |
| `app.arch` | `x64`, `arm64`, `x86`, `arm`, `other` | Processor type. |
| `features.<name>` | a count range | How often each of these was used that day (list below). |
| `perf.<metric>.<range>` | a count range | How many timings fell into each range (list below). |
| `errors[]` | up to 32 | Error signatures (below). |

**Feature names** (`features`):

| Name | Counted when |
|---|---|
| `app.start` | The window started. |
| `daemon.start` | The local session server started. |
| `crash.gui` | The window crashed. |
| `client.phone` | The phone or web client attached (any use counts as yes). |
| `session.local`, `session.wsl`, `session.ssh`, `session.other` | A session of that kind connected. |
| `agent.acp`, `agent.copilot`, `agent.claude` | An agent chat of that kind was opened. |
| `panel.editor`, `panel.viewer`, `panel.database`, `panel.browser`, `panel.widget`, `panel.settings` | That panel was opened. |
| `widget.<kind>` | A widget of that kind was shown. The kinds are `serverReady`, `testResult`, `compilationError`, `buildResult`, `stdinPrompt`, `progress`, `serviceStatus`, `apiResponse`, `dbResultGrid`, `fileGrid`, `processGrid`, `serviceGrid`, `networkGrid`, `codeGrid`, `transferProgress`, `gitStatus`, `gitDag`, `gitBlame`, `gitBisect`, `gitConflict`, `codeSummary`, `codeModules`, `httpRequest` and `checks`. A plugin's widget counts as `widget.plugin`, and any other kind as `widget.other`. A plugin's own name is never sent. |

Things the page reports (widgets, panels, agent chats) are counted at most once a minute per name, so the
ranges mean "used in that many minutes" rather than "rendered that many times".

**Timings** (`perf`): `startup`, the time from process start to the window's first request, and
`connect.local`, `connect.wsl`, `connect.ssh` and `connect.other`, the time a session connect took. Each
timing falls into one range: `<250ms`, `250ms-1s`, `1-2s`, `2-5s`, `5-10s`, `10-30s` or `30s+`.

**Error signatures** (`errors[]`):

| Field | Values |
|---|---|
| `process` | `gui` (the window) or `daemon` (the local session server). |
| `type` | The .NET exception type, if it comes from `System`, `Microsoft`, `BeagleTerm`, `PsBash`, `Tmds`, `Velopack` or `Photino`. Any other type is sent as `Other`. |
| `frames` | Up to four `Namespace.Type.Method` names from BeagleTerm's own code (`BeagleTerm.*`, `PsBash.*`), read from the program's metadata. They never include file names, line numbers, arguments or the frames of other code. |
| `count` | A count range. |

Each of these values is held to a pattern (letters, digits and `_` between dots) that cannot contain
`/`, `\`, `:`, `@`, a space or a hyphen. A path, a URL or a host name therefore cannot pass, whatever an
error was about.

### An example

```json
{
  "schema": 1,
  "installId": "3f9c1b0e8a7d4c2b9e6f5a4d3c2b1a09",
  "day": "2026-12-11",
  "app": { "version": "1.4.2", "channel": "stable", "install": "installer", "os": "windows", "osVersion": "windows-11", "arch": "x64" },
  "features": { "agent.claude": "2-4", "app.start": "1", "panel.editor": "5-9", "session.local": "2-4", "session.wsl": "1", "widget.gitStatus": "2-4" },
  "perf": { "connect.local": { "<250ms": "2-4" }, "connect.wsl": { "2-5s": "1" }, "startup": { "1-2s": "1" } },
  "errors": [ { "process": "gui", "type": "System.IO.IOException", "frames": ["BeagleTerm.App.Handlers.FileMessageHandler.ReadAsync"], "count": "1" } ]
}
```

## What is kept on your computer

To know whether you have finished a first task, BeagleTerm keeps one empty file named `first-task` directly
in the instance's data directory on this computer. It is written before the question appears. It says only
that a first task has been finished, not which one or when (the file system records the file's own date, as
for any file). It is never sent. A build without usage statistics does not write it, nor do session servers
on WSL and SSH hosts.

Everything else is kept under the instance's data directory, in `telemetry/`
(`BeagleTermPaths.TelemetryDirectory`):

- `state.json`: your answer, or that you closed the question. Only after you allow usage statistics does it
  also hold the install id, and earlier ids that "Delete my data" may still need to name.
- `current.json`: today's counts so far. It is written only after a yes, so a restart does not lose the day.
- `queue/`: finished days waiting to be sent. At most 14 are kept, and the oldest is dropped first.
- `sent.jsonl`: the log of every summary sent, refused or dropped, with the payload. It keeps at most 100
  entries and 2 MB. Settings shows it.

A "No thanks" deletes the queue and today's counts.

## Delete my data

*Settings › Privacy › Delete my data* first asks the collector to delete everything stored under each
install id this computer still knows (`DELETE /v1/install/<id>`). It then deletes the queue, today's
counts, the log and the ids on this computer. Your yes or no stays as it was. If you still allow
statistics, the next summary gets a new id. If the collector cannot be reached, the ids are kept, so a
later attempt can name them again. The collector also deletes every raw row after 90 days on its own.
The aggregates it keeps (counts per day, per version and OS) carry no install id.

## Feedback

*Settings › General › Send feedback*, *Settings › Privacy › Send feedback*, the `/feedback` command and
`bctl feedback [text]` all open the same form. You write a message and pick its kind (`bug`, `idea`,
`question` or `other`). You can also tick **Add diagnostics**, which adds:

- the `app` object above;
- a few settings whose values are choices from a list (`settings.appearance.mode`, `settings.clipboard.write`,
  `settings.clipboard.read`, `settings.inputPosition`, `settings.psbashrc.mode`, `settings.claude.tui`,
  `settings.debug.diagnostics`, `settings.attention.sound`) and whether usage statistics are on. A
  setting whose value is not a plain word is left out. Paths and font names are never included.
- up to 32 recent error signatures, in the form above. These are kept in memory only, for this purpose.

The form shows the whole message exactly as it would be sent, and rebuilds it as you type. Then you pick
where it goes:

- **A GitHub issue**: your browser opens GitHub's new-issue form with the text filled in. Nothing is
  filed until you submit it there, and the issue is public.
- **BeagleTerm's feedback service** (`POST /v1/feedback`): the same collector. The message carries no
  install id, so it cannot be linked to your summaries. This option is available once the service is
  running.

## Where it is sent

The collector's address can be set with `BEAGLE_TELEMETRY_URL`. It must be `https`, or `http` to this
machine for testing against `wrangler dev`. Without the variable, the address reserved for the collector,
`https://telemetry.dev.standardbeagle.com`, is used, but **only once a release turns it on**
(`TelemetryPolicy.DefaultCollectorLive`). Until then nothing is sent even after a yes. The log records
each day as `not-sent-no-collector`, so you can still see what would have gone.

Only the desktop window's process sends. The local session server counts its own share in memory and
hands it to the window when asked (`telemetry.drain`). It never writes the counts to disk and never sends
them itself. The web host add-on does not count or send. In this version, session servers on WSL and SSH
hosts keep their counts in memory, and those counts are never collected.

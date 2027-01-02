# Project config: `.beagleterm/*.kdl` in a repository

A repository can ship BeagleTerm configuration for the tools it uses, so that whoever opens it in
BeagleTerm gets the integration without installing anything. A tool such as kw ships its recognizer
in its own repository and in every project it scaffolds.

The config lives in `<repo>/.beagleterm/`, at the root of the git working tree. It holds:

- **recognizers**: which commands are builds, tests or lints, and how to read their output
  (the Checks chip; see [checks.md](checks.md));
- **desktop layouts**: a desktop's terminals, panels and panes, to open from the repository
  (see [desktop-layouts.md](desktop-layouts.md));
- **panels** (reserved): process-fed tool panels;
- **notification rules** (reserved): how a tool's notices are routed.

Reserved sections are parsed and stored today. Nothing acts on them yet.

A repository's config is **never applied until the user trusts it**. It can name programs to run, so
the user is asked once, and asked again whenever a file changes.

## Who decides: the daemon on the repository's host

The daemon on the host that owns the repository finds, reads, validates and trusts the config
(`SessionServer/Projects/`). A WSL or SSH repository's config is read on that host, from that host's
files. The window and `bctl` only show what the daemon decided and pass on the user's answer.

| Piece | File |
| --- | --- |
| Reading the directory, bounds, hash | `ProjectConfigFiles` |
| The schema and its errors | `ProjectConfigParser` (`ProjectConfig.cs`) |
| The user's answers | `ProjectTrustStore` (`project-trust.json`) |
| Cache, trust state, the question, the answer | `ProjectConfigService` |
| `project.config` | `ProjectRpcHandler` |
| The KDL reader (shared with the fleet inventory) | `Kdl/KdlTree.cs` |

## Finding it

The repository root is the git working-tree root the daemon already identifies for every terminal
(`project.identify`, `RepoIdentity.Root`). A linked worktree is its own root: it has its own checkout
of `.beagleterm/`. A folder that is not in a git repository has no project config.

Every `*.kdl` file directly in `.beagleterm/` is read, in ordinal name order. Subdirectories are not
read. Bounds:

- at most 32 files; a directory with more is refused whole;
- at most 64 KB per file;
- UTF-8 text;
- a symbolic link is refused (the bytes trusted are the bytes in the repository);
- a read that does not finish in 2 seconds (a FIFO named `x.kdl`) is refused.

Each refusal is an error on that file.

The daemon caches each root's config and looks at the directory again at most every 2 seconds. It
reads the files again only when a name, size or modification time changed.

## The schema

```kdl
version 1                                   // optional; a newer version is an error

recognizer "kw" {
    match "kw" "build"      kind="build"    // an argv pattern; repeat match for more
    match "kw" "verify"     kind="test"     // kind= files runs of this line under that kind
    match "kw" "check|diff" kind="lint"
    tool "kw"                               // the name on the Checks chip (default: the recognizer's name)
    parser "exec" "kw" "beagle-check"       // see "Parsers"
}

recognizer "mk" {
    match "make" "check"                    // no kind=: takes the recognizer's kind
    match "make" "build" kind="build"
    kind "test"                             // build | test | lint; needed while any match line has no kind=
    parser "generic"
}

dock "kw" "serve" kind="server"             // the icon its dock item gets
dock "kw" "watch" view="mini"               // starts as a live mini, not an icon

panel "kw-model" {                          // reserved: stored, not used yet
    command "kw" "serve" "--beagle-feed"
}

notify "kw.verify" {                        // reserved: stored, not used yet
    route "toast"
}
```

KDL here is the subset the daemon's reader takes: node names, quoted strings, numbers, `true` /
`false` / `null`, `key=value` properties, `{ }` blocks, `//` and `/* */` comments.

### Recognizers

| Entry | Meaning |
| --- | --- |
| `recognizer "<name>" { … }` | One entry. The name is letters, digits, `-`, `_` and `.`, at most 64. A name defined twice is an error, and the first definition applies. At most 64 recognizers. |
| `match "<program>" "<word>"… [kind="<kind>"]` | An argv pattern, 1 to 8 words, at most 16 `match` lines. The first word is the program's bare name: the path and `.exe`/`.cmd`/`.sh` are dropped and case is ignored. Each further word must equal the next **non-flag** argument, in order. `a\|b` gives alternatives, and `*` is any one word. Arguments after the pattern are allowed. The program cannot be `*`. The optional `kind=` (`build`, `test` or `lint`) is the kind of a run that matches this line, and wins over the recognizer's `kind`. It is the only property a `match` line takes. |
| `kind "<kind>"` | `build`, `test` or `lint`: the kind of a run whose matching line has no `kind=`. Required unless every `match` line has a `kind=`. |
| `tool "<name>"` | The tool name the run is filed under. Defaults to the recognizer's name. |
| `parser …` | Required. One of the three forms below. |

`match "kw" "check|verify"` matches `kw check`, `kw check --json src/` and `kw --quiet verify`. It
does not match `kw build` or `kwc check`.

**The kind a run gets is the kind of the line it matched.** With the `kw` recognizer above, `kw build`
is a build, `kw verify` a test and `kw check` a lint. That kind is what the Checks chip shows, what
`bctl check list|get` and `checks_get` report, and what an exec adapter is given as
`BEAGLE_CHECK_KIND`. The lines are tried in order, and the first that matches decides.

### Parsers

- **A built-in family**: `parser "dotnet"`, `"js"`, `"cargo"`, `"go"`, `"python"`, `"generic"` or
  `"all"`. Several are allowed (`parser "go" "generic"`). These are the output parsers the built-in
  table uses.
- **`json-lines`**: each output line that is a JSON object is read through a field map. The keys are
  `file`, `line`, `col`, `severity`, `code`, `message`, `test` and `outcome`. Each value is a JSON
  field name or a dotted path (`"loc.file"`). The map needs at least `message` or `test`.
  ```kdl
  parser "json-lines" {
      file "loc.file"; line "loc.line"; severity "level"; message "msg"
  }
  ```
- **`exec`**: `parser "exec" "<program>" "<arg>"…` is an adapter, given as an argv array and never run
  through a shell. It reads the captured output on stdin and writes one check record (the `check.report`
  params, validated the same way) on stdout. The contract and the bounds are in
  [checks.md, "The exec adapter"](checks.md#the-exec-adapter).

### Dock lines

The dock shows what runs behind the desktop (jobs, terminals no desktop shows) as items beside
the docked terminals. The daemon says what each one is, which picks its icon, and whether it starts as a mini (a small
live picture) or an icon. A `dock` line names a command the daemon does not know, or changes its answer:

`dock "<program>" "<word>"… [kind="<kind>"] [view="<view>"]`

The words are matched as a `match` line's are. `kind` is one of `agent`, `server`, `test`, `lint`, `build`, `script`,
`monitor`, `job`, `terminal` and `command`. `view` is `mini` or `icon`. A line needs at least one of the two. A line
with only a `kind` takes that kind's usual view: a mini for `agent`, `monitor`, `test`, `lint`, `build` and `script`,
an icon for the rest. At most 128 lines apply.

The first matching line decides, and here the user's own config is asked **before** the project's, because it is the
user's dock. What the user picks from an item's menu ("Always show as…") wins over both.

Without a matching line the daemon uses, in this order: the agent it found in the terminal, the Checks table and the
configured recognizers above, whether the program has taken the whole screen (`htop`), and a short list of well-known
servers, monitors and script runners (`WorkKindRule`).

### Desktop layouts

`layout "<name>" { … }` is a desktop to open: [desktop-layouts.md](desktop-layouts.md). `bctl desktop save` writes one. Layouts
are read from the repository only, not from the user's own config.

### The user's own config and precedence

The same schema in `~/.beagleterm/config/*.kdl` (on each host, beside `~/.beagleterm/plugins`) is the
user's own config. It is trusted because it is the user's, so it is never asked about. `project.config`
reports it as `user`, with trust `user`.

Recognizers are tried in this order:

1. a trusted project config;
2. then the user's config;
3. then the built-in table.

Within one config, files apply in name order and entries in file order. The first match wins.

### Reserved sections

`panel` and `notify` take at most one name and any body. They are checked for well-formed KDL and kept
as JSON (`{args, props, children: [{name, line, node}]}`). `bctl project config` lists them. A
later version will act on them, so a repository can ship them now.

### Errors

The parser is strict on purpose. A misspelt section in a file a repository ships must say so, not be
skipped. Every error names its file and line:

```
kw.kdl:3: unknown section "recogniser" (expected version, recognizer, dock, layout, panel, notify)
kw.kdl:7: unknown entry "shell" in recognizer "kw" (expected match, kind, tool, parser)
kw.kdl:9: match: kind="deploy" is not a kind (build, test or lint)
kw.kdl:4: recognizer "kw" has no kind (build, test or lint); it is required unless every match line gives kind=
kw.kdl:4: recognizer "kw" has no kind, and the match line at kw.kdl:6 gives no kind=; add kind "build|test|lint" to the recognizer, or kind= to each match line
kw.kdl:12: not valid KDL: unclosed '{'
```

**A file with any error contributes nothing.** A config is never half-applied. The other files still
apply. Errors are shown by `bctl project config` and in the trust notice.

## Trust on first use

A config is applied only when the user trusted **its exact bytes**. The trust key is the repository
root plus a SHA-256 over every file's name, length and bytes, in name order, together with any
refused file's error. Any byte changed, or any file added, removed or renamed, gives a new hash.
The new hash is untrusted and is asked about again.

A file that is locked, or takes more than two seconds to read, leaves the bytes unknown. There is then no
hash: the config is `untrusted`, its error is listed, nothing is asked, and the daemon reads it again at the
next look (at most every two seconds). An earlier answer stands once the same bytes are read.

| State | Meaning | Applied |
| --- | --- | --- |
| `none` | No `.beagleterm/` or no `.kdl` files | - |
| `untrusted` | Never answered for these bytes | no |
| `trusted` | The user pressed **Trust** for these bytes | yes |
| `declined` | The user pressed **Ignore** for these bytes | no |

**The question.** The first time the daemon sees a config it has no answer for, it posts **one
notice** to that project's queue ([SPEC §6.5](../design/left-rail/SPEC.md)). The daemon sees a config
when a terminal is opened in the repository, when a check runs there, or when a client asks
(`project.config`). The notice is:

- kind `action` (Needs you), severity `warning`, category `beagleterm.config`, key
  `beagleterm.project-config`;
- titled "Trust this project's BeagleTerm config?";
- its body names the repository, the files, the config hash, **every program an `exec` parser would
  run** with its arguments and the check it belongs to, every entry of every desktop layout with its command and
  host, every `dock` line, the checks every other recognizer takes and how it reads them, the reserved sections and the errors (the first 20, and how many more);
- its buttons are **Trust** and **Ignore**.

**It shows everything that trusting allows.** No list and no command is cut, and errors, which allow nothing, are the only
thing shortened. Arguments are quoted where a shell would need it, so `"a b"` and `"a" "b"` read differently. A character that
draws nothing or changes the direction of the text, and a space that is not the plain one, is written as its code: `⟨U+202E⟩`.
Words written from right to left keep their place in the line.
`bctl project config` writes them the same way; its `--json` is the reply as it is.

A config whose question would be longer than a notice holds (64 KB) **cannot be trusted**: its notice says so and has only
**Ignore**. Move long commands into a script in the repository, or keep fewer recognizers.

An answer records that it was given to this complete question. A "trusted" from before that is asked about once more if the
question of that time left out or changed something the config asks for (`EarlierQuestionLeftOut`); any other answer stands.
Trust is saved only when the notice pressed showed exactly what the files ask for now, so a question an earlier daemon asked in
other words is asked again.

It is asked once per root and hash. Looking again does not post it again or mark it unread. A config
still unanswered after a daemon restart, whose notice is still in the queue, is not asked again.

**The answer** is `notice.action`, which only a window can send, so no agent or CLI can trust a config
for the user. The daemon records the answer only if the files still hash to what the question named. A
press for bytes that changed, or could not be read just then, trusts nothing, and is asked again.

The press is carried out before it is recorded, and the notice says what came of it (`pressed.said`): "Trusted: kw. This is
saved, and its results now show in Checks." The window shows that for a few seconds, then the notice goes; the phone says it
above its bottom bar. From then on the notice no longer says "Needs you", and its question text is not shown any more. A press that saved nothing, or could not be written to disk, is refused with the reason (`not-done`) and the
question stands. An answer that could not be written applies all the same, and BeagleTerm keeps trying to write it
([Choices that are not on disk yet](../design/live-upgrade.md#choices-that-are-not-on-disk-yet)).
A press made on an older version of the question (`seen`, the `updatedAt` it had on screen) is refused with `superseded`, and does nothing.

- No agent can post or replace the question. `notice.post` refuses a key or category that starts with
  `beagleterm.` (`reason: "reserved"`).
- A notice a terminal posted is never taken as the answer.
- Until the user answers, the config is ignored and the notice stays under Needs you. That is the
  visible side of "ignored", never a silent pass.

**Where answers live.** `project-trust.json` in the daemon's data directory (per instance, beside
`projects.db`). There is one answer per root, at most 1,000, and the oldest is forgotten first. The
file is staged, flushed and renamed. A file that cannot be read trusts nothing. Every config is then
untrusted until it is answered again.

**Changing your mind.** `bctl project config --ask-again` (`project.config {askAgain: true}`)
forgets this host's answer for the repository and posts the question again. It never trusts anything.

**What trust means.** Trusting a config trusts the programs it names. An `exec` adapter given as a path
inside the repository (`./tools/kw-adapter`) is the repository's code, and its own bytes are not part
of the hash. Trust a config only if you trust the repository.

## Wire

`project.config {path, askAgain?}`: anyone may ask. `path` is an absolute path anywhere in the
repository. Asking raises the trust question for a config nobody has answered for.

```jsonc
{
  "path": "/home/me/kw/src",
  "repoRoot": "/home/me/kw",
  "trust": "untrusted",
  "config": {
    "repoRoot": "/home/me/kw", "configDir": "/home/me/kw/.beagleterm", "exists": true,
    "files": [{ "name": "kw.kdl", "bytes": 214 }],
    "hash": "3f2a…", "trust": "untrusted", "applies": false,
    "errors": [{ "file": "kw.kdl", "line": 7, "message": "…", "text": "kw.kdl:7: …" }],
    "recognizers": [{ "name": "kw", "source": "project", "file": "kw.kdl", "line": 3,
                      "matches": ["kw build", "kw verify", "kw check|diff"],
                      "matchKinds": ["build", "test", "lint"], "kind": null, "tool": "kw",
                      "parser": { "type": "exec", "argv": ["kw", "beagle-check"] } }],
    "reserved": [{ "section": "panel", "name": "kw-model", "file": "kw.kdl", "line": 10, "body": { } }]
  },
  "user": { "configDir": "/home/me/.beagleterm/config", "trust": "user", "applies": true, "…": "as config" },
  "effective": [ /* the recognizers in effect, in the order they are tried: project, then user */ ],
  "daemonInstanceId": "…"
}
```

In a recognizer, `matchKinds` runs parallel to `matches`: the kind a run matching that line is filed
under, its own `kind=` or else the recognizer's. `kind` is the recognizer's own and is `null` when every
`match` line names one.

A path outside any repository answers `{repoRoot: null, trust: "none", reason: "no-repo"}`, still with
`user` and `effective`. A
repository that cannot be read answers `reason: "unreadable"`. A relative path is refused
(`bad-request`).

## CLI

```
bctl project config [--repo <dir>] [--ask-again] [--json] [--host <uri>]
```

It prints the repository, the files and the hash, the trust state, every error as `file:line`, the
user's config, the recognizers in effect in the order they are tried (with where each is defined, and
a match line whose kind differs from its recognizer's shown with it: `kw build (build)`), and the
sections stored for later.
`--repo` defaults to the current directory. There is no `trust` verb: trusting is the notice's button.

## Not covered

- Panels and notification rules are stored, not acted on.
- No window UI beyond the notice. The trust state is shown by `bctl project config`.
- A folder that is not a git repository has no project config.

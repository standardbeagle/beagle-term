---
id: serve
title: Serve from the file explorer
sidebar_label: Serve
sidebar_position: 7
---

# Serve from the file explorer

A web page or a web app's folder can be started from wherever you see it in a file explorer: a
directory listing (`ls`, `Get-ChildItem`), the file viewer's folder view, a folder panel, or the
file tree. The server runs in a new terminal on the host the files are on (this computer, a WSL
distro or an SSH host), in that folder, on the current desktop beside the explorer. You can see it,
type into it and kill it like any other terminal.

## What you see

| Where | Menu |
|-------|------|
| An `.html`, `.htm`, `.xhtml` or `.svg` file in a listing | Its action menu (right-click, `.`, the Menu key, or long-press) has **Serve ▸** |
| A file in the file tree | Click it, press Enter, right-click it or press the Menu key: its **File actions** menu has **Serve ▸** for a page file, and **Download file** |
| A folder in a listing or in the file tree | Its menu has **Serve ▸** when the folder is a web-app root or has an `index.html` |
| The folder a listing shows | The listing's toolbar shows a **▶ Serve ▸** button once you point at or focus the listing and its folder can be served |

**Serve ▸** opens the Serve submenu. Each entry shows the command it will run, for example
`dev  —  pnpm dev`. Choosing one starts it in a terminal named for what it runs and where, for
example `pnpm dev · web`.

If the same command is already running in that folder, it is not offered again. Instead you get
**dev: running — go to terminal**, and **dev: open in browser** once the host can see the port it
listens on.

A menu appears only for what the host says can be served. A file or folder with nothing to serve
gets no **Serve ▸**, and a session server too old to answer leaves the menus as they were.

## What runs

The host's session server reads a few named files directly in the folder (never below it). It
reads at most 256 KB of each and never follows a link out of the folder. Serve-like commands come
first, in this order: `dev`, `start`, `serve`, `watch`, `preview`, `develop`, `storybook`, `web`,
`runserver`. Everything else follows in the order the config lists it.

| Config | Entries |
|--------|---------|
| `package.json` `scripts` | Every script. The package manager comes from the lockfile in the folder or above it, up to the repository root: `pnpm-lock.yaml` or `pnpm-workspace.yaml` → `pnpm dev`, `yarn.lock` → `yarn dev`, `bun.lockb` or `bun.lock` → `bun run dev`, `package-lock.json` → `npm run dev` (`npm start`). Without a lockfile, the `packageManager` field decides, else npm |
| `vite.config.*`, `next.config.*`, `astro.config.*`, `nuxt.config.*` with no scripts | The framework's dev and preview/start, through the package manager (`npx vite`, `pnpm exec vite preview`) |
| `deno.json` / `deno.jsonc` `tasks` | `deno task <name>` |
| `Procfile` | Each process type, run by the host's shell (`sh -c`, or `cmd /c` on Windows) |
| `manage.py` | `python3 manage.py runserver` (`py -3` on Windows; `uv run python …` with `uv.lock`, `poetry run python …` with `poetry.lock`) |
| `pyproject.toml` depending on `fastapi` or `flask` | One entry per app object defined at module level (`app = FastAPI()`, `app = Flask(__name__)`) in `main.py`, `app.py`, `server.py`, `wsgi.py` or `asgi.py` directly in the folder: `python3 -m uvicorn main:app --reload` or `python3 -m flask --app app:app run --debug` (`uv run …` with `uv.lock`, `poetry run …` with `poetry.lock`, `py -3` on Windows). An app built by a factory or in a package below the folder is not guessed at |
| An ASP.NET `*.csproj` (`Microsoft.NET.Sdk.Web`) | `dotnet watch run` and `dotnet run` (`--project` when there are several) |
| `Cargo.toml` | `cargo leptos watch` with Leptos metadata; `trunk serve` with a `Trunk.toml`; `dx serve` with a `Dioxus.toml`; `cargo run` for a single binary crate (`src/main.rs`, no `[workspace]`) that depends on `axum`, `actix-web`, `rocket`, `warp`, `poem` or `salvo`. Nothing otherwise |
| `Makefile` | Targets named `dev`, `serve`, `watch`, `start`, `run`, `preview` |
| `index.html` in the folder, or a page file | **Serve folder (static)** / **Serve page.html** |

A monorepo root lists the root's own scripts; open a package's folder for its scripts.

### The static server

The host's own tools, in this order: Python's `http.server` (the `py` launcher first on Windows,
where `python3` is often the Store's placeholder), else `npx --yes serve`. It binds to `127.0.0.1`
on a free port the session server chooses. A host with neither shows the entry as unavailable and
says what to install.

## Opening the page

After a start, the session server waits up to two minutes for the terminal to listen. It reads the
listening ports of the terminal's processes (the same reading the project view uses for a
terminal's resources): from `/proc` on Linux and WSL, and on Windows from the system's TCP table
(`GetExtendedTcpTable`), matched to the terminal's process tree. For the static server it also checks whether its port accepts a
connection.

- **Static server**: the page opens in a browser panel as soon as the port answers.
- **Dev server**: you get a **Server Ready** notification with **Open**. This is the same offer a
  dev server that prints `Local: http://…` raises, and it appears only once per port. Open goes
  where Settings > General > "Open web pages in" says. In your own browser that is the profile chosen under "Browser profile".

A port on a WSL or SSH host is forwarded to this computer first, as for any page opened from a
host.

On a macOS host the session server cannot read a terminal's ports yet, so **open in browser** is
not offered for a running dev server there, and no **Server Ready** notification comes from Serve.
A dev server that prints its `Local:` address still raises one.

## From a terminal or an agent

    bctl serve                     # what the current folder can be served with
    bctl serve list ~/web --json   # the session server's answer, as JSON
    bctl serve run dev             # start it as an operation here, wait until it listens, print its URL
    bctl serve run static site/    # the static server for a folder

`--host wsl://Distro` or `--host ssh://host` asks another host; give the folder's absolute path
there. `serve run` does not start an entry that is already running: it prints `alreadyRunning`
and the terminal's id. A server started this way (an entry marked serve-like, or the static server) asks to be
run again if the session server stops while it runs. Any other script from the list (`build`, `deploy`) does
not: it stays ended until you start it again. Open the URL with `bctl open --panel <url>`.

An agent has the same two acts as MCP tools: `serve_list {path}` returns the session server's
answer, and `serve_run {path, entry}` starts one and returns its `url`, `operationId` and
`processId` (`no_wait`, `timeout` and `host` as on the CLI).

## Where it lives

- Detection: `ServeDetector` and `ServeRpcHandler` in
  `src/BeagleTerm.SessionServer/Capabilities/Serve/`. These handle `serve.detect` and
  `serve.waitListening`, and the contracts are in `BeagleTerm.Capabilities/ServeContracts.cs`.
- GUI forwarder: `ServeProxy` and `ServeMessageHandler`, for `serve:detect` and
  `serve:waitListening`.
- Frontend:
  - `lib/stores/serve.svelte.ts`: the cache, starting a server, and the offer to open it.
  - `lib/utils/serve-menu.ts`: the items.
  - `lib/components/ServeMenu.svelte`: the submenu.
  - It is opened from `FilePopoverLayer`, `FileListing` and `FileTreeNode`.
- Ports on Windows: `WindowsListeningPorts` beside `ProcessTreeProbe` in
  `src/BeagleTerm.SessionServer/Capabilities/ProjectView/`.
- CLI and MCP tools (`serve_list`, `serve_run`): `tools/bctl/serve.go`.

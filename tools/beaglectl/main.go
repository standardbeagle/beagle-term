// beaglectl is a CLI tool for interacting with a running BeagleTerm instance
// via its Unix domain socket control interface.
package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

var version = unstampedVersion

func main() {
	// Started as `tmux` (the daemon's tmux-shim copy): be tmux, not beaglectl.
	if isTmuxName(os.Args[0]) {
		os.Exit(tmuxMain(os.Args[1:]))
	}
	// Started as `program-ask` (the packages' copy): the Program Question Protocol's standard helper.
	if isProgramAskName(os.Args[0]) {
		os.Exit(programAskMain(os.Args[1:], os.Getenv, os.Stdin, os.ReadFile, os.Stdout, os.Stderr))
	}
	// Started by ssh / sudo / git as their askpass under `secret run --askpass`: answer the prompt.
	if askpassMode(os.Args, os.Getenv) {
		os.Exit(cmdAskpass(os.Args[1:]))
	}
	if len(os.Args) < 2 {
		printUsage()
		os.Exit(1)
	}

	cmd := os.Args[1]
	args := os.Args[2:]

	// $BROWSER calls `beaglectl <url>`: an address in the command position is an open.
	if looksLikeURL(cmd) {
		cmdOpen(os.Args[1:])
		return
	}

	if c := findCommand(cmd); c != nil {
		if err := checkTargetFlags(c.name, args); err != nil {
			fatal(err.Error())
		}
		c.run(args)
		return
	}
	fmt.Fprintf(os.Stderr, "beaglectl: unknown command %q\n", cmd)
	printUsage()
	os.Exit(1)
}

// command is one `beaglectl <verb>`. The table below is the dispatch itself, so the verbs
// `beaglectl capabilities` reports and the skills' drift test reads are exactly the ones that run.
type command struct {
	name    string
	aliases []string
	hidden  bool // still dispatched (to say what replaced it), never reported as a verb
	run     func(args []string)
}

// commands is filled in init: cmdCapabilities reads it, which a package-level initializer could not.
var commands []command

func init() {
	window := func(domain string) func([]string) { return func(a []string) { cmdWindow(domain, a) } }
	commands = []command{
		{name: "open", run: cmdOpen},
		{name: "exec", run: cmdExec},
		{name: "var", run: cmdVar},
		{name: "list", run: cmdList},
		{name: "status", run: cmdStatus},
		{name: "widget", run: cmdWidget},
		{name: "report", run: func([]string) { cmdReport() }},
		{name: "feedback", run: cmdFeedback},
		{name: "send", run: cmdSend},
		// The GUI control socket never had exec.wait. Waiting is an operation on the daemon now.
		{name: "wait", hidden: true, run: func([]string) {
			fatal("wait was replaced by: beaglectl op wait <operation-id> (see beaglectl help)")
		}},
		{name: "hooks", run: cmdHooks},
		{name: "skill", run: cmdSkill},
		{name: "plugin", run: cmdPlugin},
		{name: "agents", run: cmdAgents},
		{name: "activity", run: cmdActivity},
		// The agent plugin's turn hooks (turn.go): prompts and their turns for the project view.
		{name: "turn", hidden: true, run: cmdTurn},
		{name: "resume", run: cmdResume},
		{name: "op", run: cmdOp},
		{name: "check", run: cmdCheck},
		{name: "templates", aliases: []string{"template"}, run: cmdTemplates},
		{name: "shells", aliases: []string{"shell"}, run: cmdShells},
		{name: "term", run: cmdTerm},
		{name: "desktop", run: cmdDesktop},
		{name: "browser", run: cmdBrowser},
		{name: "editor", run: window("editor")},
		{name: "viewer", run: window("viewer")},
		{name: "panel", run: window("panel")},
		{name: "chat", run: window("chat")},
		{name: "overlay", run: window("overlay")},
		{name: "dock", run: window("dock")},
		{name: "window", run: window("window")},
		{name: "screenshot", run: func(a []string) { cmdWindow("window", append([]string{"screenshot"}, a...)) }},
		{name: "http", run: cmdHTTP},
		{name: "serve", run: cmdServe},
		{name: "mcp", run: cmdMCP},
		{name: "tmux", run: func(a []string) { os.Exit(tmuxMain(a)) }},
		{name: "msg", run: cmdMsg},
		{name: "events", run: cmdEvents},
		{name: "shutdown", run: cmdShutdown},
		{name: "procs", run: cmdProcs},
		{name: "tag", run: cmdTag},
		{name: "secret", run: cmdSecret},
		{name: "fleet", run: cmdFleet},
		{name: "paths", run: cmdPaths},
		{name: "provenance", run: cmdProvenance},
		{name: "web", run: cmdWeb},
		{name: "surface", run: cmdSurface},
		{name: "notice", run: cmdNotice},
		{name: "backlog", run: cmdBacklog},
		{name: "ask", run: cmdAsk},
		{name: "edit", run: cmdEdit},
		{name: "project", run: cmdProject},
		{name: "docs", run: cmdDocs},
		{name: "top", run: cmdTop},
		{name: "interview", run: cmdInterview},
		{name: "capabilities", run: cmdCapabilities},
		{name: "version", aliases: []string{"--version"}, run: func([]string) { fmt.Println(version) }},
		{name: "help", aliases: []string{"--help", "-h"}, run: func([]string) { printUsage() }},
	}
}

// findCommand is the command a verb (or one of its aliases) names, or nil.
func findCommand(verb string) *command {
	for i := range commands {
		if commands[i].name == verb {
			return &commands[i]
		}
		for _, a := range commands[i].aliases {
			if a == verb {
				return &commands[i]
			}
		}
	}
	return nil
}

// commandNames is every verb beaglectl dispatches and reports, in dispatch order (no aliases, nothing hidden).
func commandNames() []string {
	var names []string
	for _, c := range commands {
		if !c.hidden {
			names = append(names, c.name)
		}
	}
	return names
}

func printUsage() {
	fmt.Fprintf(os.Stderr, `beaglectl — BeagleTerm CLI tool v%s

Usage:
  beaglectl exec <command>          Execute a PowerShell command, get JSON output
  beaglectl var <name>              Read a PowerShell variable value
  beaglectl list [sessions|bg|jobs] List active resources
  beaglectl status                  Terminal status (cwd, git, running state)
  beaglectl status set|clear|list   This terminal's status-bar items (beaglectl status help)
  beaglectl widget <id>             Get widget data by ID
  beaglectl widget publish <name> --json <doc|-> | --file <path>   Publish a live table, list or chart into the
                                window (replaced in place on each publish); widget remove <name>, widget list
  beaglectl report                  Open the problem-report form in the running window
  beaglectl feedback [text...]      Open the Send feedback form in the running window, filled in with the text;
                                    you review it and pick where it goes. With no window, prints a GitHub issue link
  beaglectl send <type> <json>      Send an arbitrary message
  beaglectl op start [--host <uri>] [--cwd <dir>] [--report-to <id|self>] [--end-with-parent] [--once] [--tag <t>]... [--wait [--timeout <s>]] -- <cmd> [args]   Run a command in the session server;
                                it keeps running after this process exits ("--wait" mirrors its exit code;
                                "--end-with-parent" ends it with its parent instead; "--once": never re-run
                                after a server replace cuts it off - deploys, pushes)
  beaglectl op start --template <name> [--name <title>] [--cwd <dir>] [--host <uri>] "<task>"   Start an agent template:
                                the host's daemon fills in its command and role, the task is one argument
  beaglectl serve [list] [<path>] [--json]   What a folder or page can be served with (its web-app config's commands,
                                a static server), as the file explorers' Serve menu shows it; serve run <entry> starts
                                one as an operation there and prints its URL (beaglectl serve help)
  beaglectl templates [--json] [--host <uri>]   The agent templates on this host: name, description, command
  beaglectl shells [--json] [--host <uri>]   The Windows shells a WSL host can open, and why one cannot be:
                                start one with  op start -- windows:pwsh
  (every "op" command takes --host wsl://[Distro] | ssh://[user@]host[:port], or BEAGLE_HOST)
  beaglectl check list|get|report  Build/test/lint results the daemon recognised: counts, file:line diagnostics,
                                failed tests (beaglectl check help)
  beaglectl activity list [--needs-input]   Every live process and what it is doing (waiting on you / working / idle)
  beaglectl activity status <state> [--msg T] [--progress N] [--id ID] [--kind K] [--app A] [--title T]
                                            From a script: write an OSC 7501 Program Status report to this terminal
                                            (in-band: any host, no daemon connection; the recommended way)
  beaglectl activity report --state <s>     From an agent hook: say what this terminal is doing (uses BEAGLE_PROCESS_ID)
  beaglectl activity report --badge k=v     Show a status badge (k=v) on this terminal's dock card and desktop row;
                                            --badge-action k=<id> makes it clickable (a process.badgeClicked event),
                                            --clear-badge k / --clear-badges removes them (at most 4; only your own)
  beaglectl open [--panel [--new]|--system] [--json] <url>   Open a page on the machine the window is on, where
                                Settings > General > "Open web pages in" says (the system browser unless changed);
                                --panel always opens a BeagleTerm browser panel (reusing one showing the same
                                site unless --new) and prints {"panelId","url","originalUrl","reused",...} as JSON,
                                --system always the system browser. A localhost port of this host is forwarded
                                first. Terminals get BROWSER=beaglectl on Linux hosts, so "beaglectl <url>" does
                                the same (beaglectl open --help)
  beaglectl browser <verb> [value]  Drive a browser panel in the running window: open, snapshot, click, type, eval, console, network …
                                (beaglectl browser help lists the verbs; add --panel <id> to pick one). Goes
                                through this host's daemon, so it works from WSL/SSH terminals too
  beaglectl editor open|list|read|write|save|close [<path|id>] [--line N] [--column N] [--desktop D]
                                Editors in the window, from any host: open a file of this host (relative
                                paths are taken against your cwd), read or replace a buffer (write takes
                                --text or stdin and leaves it unsaved), save, close (refused when unsaved)
  beaglectl viewer open|list|close [<path|id>]   Viewer overlays (images, video, PDF, markdown …); open --panel shows it beside the terminal
  beaglectl panel kinds|open|list|read|refresh|close [<kind|id>] [--repo dir] [--process id]
                                Widget panels (git status, log, branches …) bound to a repository
  beaglectl chat open|list|close [<acp|claude|id>] [--agent copilot|agy|opencode|codex|cursor|<cmd>] [--permission ask|accept-edits|allow-all]   Agent chat overlays
  beaglectl overlay list|focus [<id>]       Everything shown over a desktop, and bring one forward
  beaglectl dock list|move|show|hide        The dock: its columns, and moving a terminal to one
  beaglectl screenshot [--out file.png] [--max-width N] [--desktop D]
                                A PNG of the BeagleTerm window (that window only, never the screen) for
                                diagnosing what it shows; default ./beagleterm-<time>.png, 1600 px wide.
                                The user sees a toast saying who took it. Same as "window screenshot"
                                (these take --desktop <id|name>, --timeout <s> and --host; "<domain> help"
                                lists the verbs. They go through this host's daemon to the window holding
                                your terminal, so they work from WSL/SSH terminals too)
  beaglectl http [--send [--json]] [--desktop D] <curl args> | curl <line…> | wget <line…>
                                Open the HTTP request panel beside this terminal, filled in from curl- or
                                wget-style arguments (parsed by this host's session server), without
                                sending; --send sends it from this host, --send --json prints the response
                                and opens nothing. A curl or wget you type yourself runs the real program
  beaglectl resume set [--pid N] [--cwd DIR] -- PROGRAM [ARGS...]   Tell this terminal how to start a program again
                                after the session server restarts (OSC 7577; each word is one argument)
  beaglectl resume clear [--pid N]   Withdraw it. Both do nothing outside a terminal that offers resume
  beaglectl resume claude-hook       Claude Code SessionStart hook: records 'claude ... --resume <session>'
  beaglectl hooks print <claude|codex|gemini>  Print the hook config that makes that AI CLI report to BeagleTerm
  beaglectl hooks install <claude|codex|gemini> [--dry-run] [--project]   Merge it into that CLI's settings (keeps your config, saves a backup)
  beaglectl skill print|install [--dry-run] [--project]   Teach Claude Code these commands (writes .claude/skills/beaglectl/SKILL.md; saves a backup)
  beaglectl plugin install [--scope user|project|local] [--dry-run]   Install the beagleterm Claude Code plugin (all skills +
                                the MCP server) from files this binary carries; works offline, on any host
  beaglectl plugin export|path [--dir <path>]   Write the plugin's marketplace out / print where it goes
  beaglectl agents setup --agent <claude|codex|opencode|gemini|copilot|all> [--scope user|project] [--dry-run]
                                Register the MCP server and skills with those agent CLIs (keeps your config, saves backups)
  beaglectl secret list|has|run|set|import  Use and add keys the user stored in Settings > Secrets: "secret run [<name>...] -- <cmd>"
                                runs <cmd> with them in its environment (values are never printed)
  beaglectl op list [--running]     List operations the session server knows (works with the GUI closed)
  beaglectl op get <id>             Read one operation: state, exit code, output tail
  beaglectl op wait <id> [--timeout <s>]   Block until it ends; exit status is its exit code
                                (124 still running, 125 unknown, 130 cancelled)
  beaglectl op cancel <id> [--force <clientId>|user]   Stop it; naming an agent holder to override, or asking the user
  beaglectl term list [--needs-input]       Live terminals on the daemon and their state (JSON)
  beaglectl term read <id> [--json]         The visible screen as plain text
  beaglectl term send <id> [--enter] [--] <text> Type text into a terminal (after -- it is all text)
  beaglectl term key <id> <key>...          Press keys: enter esc tab up down ctrl-c ...
  beaglectl term wait <id> --until <needs-input|working|idle|exited> [--timeout <s>] [--after-change]
                                (0 reached, 124 timed out, 125 no such terminal)
  beaglectl term watch <id> [--json] [--styles] [--count N] [--timeout <s>]   Stream a terminal's screen: snapshot, deltas, state, exit
  beaglectl term kill <id> [--force <clientId>|user]   End a terminal ("user": ask the user in the window)
  beaglectl term rename <id> <name…>       Name a terminal (every surface shows it; kept by its daemon)
  beaglectl term split <id> | --off        Show a terminal beside the foreground one (needs the GUI running)
  beaglectl term split --template <name> [--name <title>] [--cwd <dir>] [--down] "<task>"
                                Start an agent template in a new pane beside this terminal
  beaglectl desktop list                   This host's desktops (tabs), plus those the window says other hosts own
  beaglectl desktop new <name…>            A new desktop on this host; a tab appears in the window
  beaglectl desktop rename <desktop> <name…> | close <desktop> | attach <desktop> | shutdown <desktop>
  beaglectl desktop move <process> <desktop>   Move a terminal to another desktop (any host's, via the window)
  beaglectl desktop dock|undock <process> [--size N] [--column C]   Dock (column C: id, position or preview|compact) or pane;  desktop pin <process> [--off]
  beaglectl desktop focus <desktop|process>    Bring it forward (switches tab only if the window has focus)
  beaglectl desktop split <process> [--beside <process>] [--down] [--off]
  (term commands take --host like "op")
  beaglectl shutdown status|announce|cancel   Is this host's session server about to stop or be replaced, and
                                which terminals are still working; announce and cancel are the user's and the
                                operator's (beaglectl shutdown --help)
  beaglectl procs leftover [--reap [--pid N]...] | mode [off|report|auto]   Processes this host's terminals'
                                agents left running after they ended, and their clean-up (beaglectl procs --help)
  beaglectl events watch|query|emit   What happens on this host's daemon as it happens: terminals starting, changing
                                state, exiting; messages, operations, desktops, panes; custom events (beaglectl events --help)
  beaglectl fleet lease|renew|release|status|resources   Take turns on shared machines (E2E boxes): wait for one,
                                hold it while this terminal lives, release it (beaglectl fleet --help)
  beaglectl fleet top|reserve|unreserve|cancel   What every machine's tman runs; book capacity before heavy work
  beaglectl provenance <host> <pid|run-id>   Which terminal (project, agent, pane) started a process or tman run
  beaglectl tag <proc> team:x role:y   Label a terminal for --select tag:… (beaglectl tag --help)
  beaglectl surface pin|post|ask|wait|close|list   Show notes, tables, charts, forms or HTML beside this terminal and
                                collect the user's answer (beaglectl surface --help)
  beaglectl notice post|list|withdraw|wait   Post status updates, answers and "your action needed" to this
                                project's notice queue in the window, so they are not lost in scrollback
                                (beaglectl notice --help)
  beaglectl backlog add|list|remove|move|pause|resume|retry|source   Queue agent sessions (claude, agy) for a project;
                                this host's session server starts each when there is room (beaglectl backlog --help)
  beaglectl ask --title <q> [--option id=label[:detail]]... [--recommend id] [--multi|--text|--confirm]
                                Ask the user and print their answer, through the open Program Question
                                Protocol (any terminal that implements it); same as program-ask (--help)
  beaglectl edit [--wait] <file>   Have the user edit a file in the window and wait until they close it: an
                                $EDITOR for git, crontab and agents (EDITOR="beaglectl edit --wait");
                                falls back to $PROGRAM_EDIT_EDITOR or vi (beaglectl edit --help)
  beaglectl edit --git REV|--against PATH <file>   Offer the user a diff of the file (at a Git revision, or
                                another file, against it)
  beaglectl project config [--repo <dir>] [--ask-again] [--json]   The repository's BeagleTerm config
                                (.beagleterm/*.kdl) as this host's daemon reads it: files, trust, errors,
                                recognizers (beaglectl project --help)
  beaglectl docs [list|view|review] [<file|dir>]   Browse plans and dev docs beside this terminal and review them:
                                Approve / Request changes is written back to the doc (beaglectl docs --help)
  beaglectl interview ask|wait|summary|done|close   Ask the user rounds of questions in a page beside this
                                terminal; the answers come back to you (beaglectl interview --help)
  beaglectl top [--once] [--json]   Terminals with CPU, memory, project, branch and ports, beside this terminal
  beaglectl mcp                     MCP server on stdio: these terminals as tools for an agent
                                (claude mcp add beagleterm -- beaglectl mcp)
  beaglectl tmux <tmux command>     The tmux personality: split-window, send-keys, capture-pane, list-panes,
                                kill-pane, display-message -p … against this terminal's panes. Terminals
                                find it as "tmux" (TMUX is set), so tmux-driving agents open their panes here.
  beaglectl paths                   Where BeagleTerm keeps things, and the daemon beaglectl finds
  beaglectl web start|stop|status|autostart   The optional web host add-on for your other devices (beagle-web, needs
                                the ASP.NET Core runtime): 127.0.0.1 only;
                                start [--port N] [--allow-host <name.ts.net:8443>] [--at-login];
                                --at-login also starts it at every log-in with the same arguments
                                (autostart status|off shows or removes that entry)
  beaglectl capabilities [--json] [--host <uri>]   This beaglectl's version and verbs, the session server's
                                version, instance, methods and features, whether a window is reachable, and
                                which features (term watch, msg send --when-ready …) work here
  beaglectl version                 Print version
  beaglectl help                   Show this help

Flags:
  --pretty    Pretty-print JSON output
  --session   Specify session ID

Environment:
  BEAGLE_CONTROL_SOCKET  Unix socket path (auto-discovered)
  BEAGLE_CONTROL_KEY     Authentication key (auto-discovered)
  BEAGLE_DAEMON_SOCKET   Session-server socket for "beaglectl op" (auto-discovered)
  BEAGLE_DAEMON_KEY      Its key, when the daemon wants one
  BEAGLETERM_INSTANCE    Which instance's daemon to find (default: the installed app's)
  PROGRAM_QUESTION_SOCKET, PROGRAM_QUESTION_TOKEN   The Program Question / Edit endpoint (ask, edit)
`, version)
}

// parseFlagsAndArgs extracts --pretty and --session flags from args.
func parseFlagsAndArgs(args []string) (remaining []string, pretty bool, sessionID string) {
	for i := 0; i < len(args); i++ {
		switch {
		case args[i] == "--pretty":
			pretty = true
		case args[i] == "--session" && i+1 < len(args):
			i++
			sessionID = args[i]
		case strings.HasPrefix(args[i], "--session="):
			sessionID = strings.TrimPrefix(args[i], "--session=")
		default:
			remaining = append(remaining, args[i])
		}
	}
	return
}

func outputJSON(v any, pretty bool) {
	var data []byte
	var err error
	if pretty {
		data, err = json.MarshalIndent(v, "", "  ")
	} else {
		data, err = json.Marshal(v)
	}
	if err != nil {
		fmt.Fprintf(os.Stderr, "beaglectl: json encode error: %v\n", err)
		os.Exit(1)
	}
	fmt.Println(string(data))
}

func fatal(msg string) {
	fmt.Fprintf(os.Stderr, "beaglectl: %s\n", msg)
	os.Exit(1)
}

// bctl is a CLI tool for interacting with a running BeagleTerm instance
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
	// Started as `tmux` (the daemon's tmux-shim copy): be tmux, not bctl.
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

	// $BROWSER calls `bctl <url>`: an address in the command position is an open.
	if looksLikeURL(cmd) {
		if file := os.Getenv(openURLFileVar); file != "" {
			if err := handURLToFile(cmd, file); err != nil {
				fatal(err.Error())
			}
			return
		}
		cmdOpen(os.Args[1:])
		return
	}

	if c := findCommand(cmd); c != nil {
		if c.inUsage && len(args) > 0 && (args[0] == "--help" || args[0] == "-h") {
			fmt.Print(usageOf(c.name))
			return
		}
		if err := checkTargetFlags(c.name, args); err != nil {
			fatal(err.Error())
		}
		c.run(args)
		return
	}
	fmt.Fprintf(os.Stderr, "bctl: unknown command %q\n", cmd)
	printUsage()
	os.Exit(1)
}

// command is one `bctl <verb>`. The table below is the dispatch itself, so the verbs
// `bctl capabilities` reports and the skills' drift test reads are exactly the ones that run.
type command struct {
	name    string
	aliases []string
	hidden  bool // still dispatched (to say what replaced it), never reported as a verb
	inUsage bool // no help text of its own: --help prints its lines of `bctl help`
	run     func(args []string)
}

// commands is filled in init: cmdCapabilities reads it, which a package-level initializer could not.
var commands []command

func init() {
	window := func(domain string) func([]string) { return func(a []string) { cmdWindow(domain, a) } }
	commands = []command{
		{name: "open", run: cmdOpen},
		{name: "port", run: cmdPort},
		{name: "claude", run: cmdClaude},
		{name: "exec", inUsage: true, run: cmdExec},
		{name: "var", inUsage: true, run: cmdVar},
		{name: "list", inUsage: true, run: cmdList},
		{name: "status", run: cmdStatus},
		{name: "action", run: cmdAction},
		// The bundled UI actions' commands (New agent here, Remove this worktree).
		{name: "agent-here", run: cmdAgentHere},
		{name: "widget", run: cmdWidget},
		{name: "report", inUsage: true, run: func([]string) { cmdReport() }},
		{name: "feedback", inUsage: true, run: cmdFeedback},
		{name: "send", inUsage: true, run: cmdSend},
		// The GUI control socket never had exec.wait. Waiting is an operation on the daemon now.
		{name: "wait", hidden: true, run: func([]string) {
			fatal("wait was replaced by: bctl op wait <operation-id> (see bctl help)")
		}},
		{name: "hooks", run: cmdHooks},
		{name: "skill", run: cmdSkill},
		{name: "plugin", run: cmdPlugin},
		{name: "agents", run: cmdAgents},
		{name: "activity", inUsage: true, run: cmdActivity},
		// The agent plugin's turn hooks (turn.go): prompts and their turns for the project view.
		{name: "turn", hidden: true, run: cmdTurn},
		{name: "resume", run: cmdResume},
		{name: "op", inUsage: true, run: cmdOp},
		{name: "check", run: cmdCheck},
		{name: "templates", aliases: []string{"template"}, run: cmdTemplates},
		{name: "shells", aliases: []string{"shell"}, run: cmdShells},
		{name: "term", inUsage: true, run: cmdTerm},
		{name: "desktop", inUsage: true, run: cmdDesktop},
		{name: "browser", run: cmdBrowser},
		{name: "editor", run: window("editor")},
		{name: "viewer", run: window("viewer")},
		{name: "panel", run: window("panel")},
		{name: "chat", run: window("chat")},
		{name: "overlay", run: window("overlay")},
		{name: "dock", run: window("dock")},
		{name: "window", run: window("window")},
		{name: "screenshot", inUsage: true, run: func(a []string) { cmdWindow("window", append([]string{"screenshot"}, a...)) }},
		{name: "http", run: cmdHTTP},
		{name: "serve", run: cmdServe},
		{name: "mcp", run: cmdMCP},
		{name: "tmux", run: func(a []string) { os.Exit(tmuxMain(a)) }},
		{name: "msg", run: cmdMsg},
		{name: "events", run: cmdEvents},
		{name: "shutdown", run: cmdShutdown},
		{name: "procs", run: cmdProcs},
		{name: "containers", aliases: []string{"container"}, run: cmdContainers},
		{name: "cleanup", run: cmdCleanup},
		{name: "proof", run: cmdProof},
		{name: "conversations", aliases: []string{"conversation"}, run: cmdConversations},
		{name: "addon", aliases: []string{"addons"}, run: cmdAddon},
		{name: "service", aliases: []string{"services"}, run: cmdService},
		{name: "tag", run: cmdTag},
		{name: "secret", run: cmdSecret},
		{name: "fleet", run: cmdFleet},
		// The hub step guard's shims call this (guard.go); the rule is the daemon's.
		{name: "guard", hidden: true, run: cmdGuard},
		{name: "paths", run: cmdPaths},
		{name: "provenance", run: cmdProvenance},
		{name: "formats", run: cmdFormats},
		{name: "web", inUsage: true, run: cmdWeb},
		{name: "surface", run: cmdSurface},
		{name: "notice", run: cmdNotice},
		{name: "backlog", run: cmdBacklog},
		{name: "branches", run: cmdBranches},
		{name: "worktree", run: cmdWorktree},
		{name: "ask", run: cmdAsk},
		{name: "edit", run: cmdEdit},
		{name: "project", run: cmdProject},
		{name: "machines", run: cmdMachines},
		{name: "accounts", run: cmdAccounts},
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

// commandNames is every verb bctl dispatches and reports, in dispatch order (no aliases, nothing hidden).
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
	fmt.Fprintf(os.Stderr, usageText, version)
}

// usageOf is one verb's lines of the usage text: each entry that starts with it, and the lines that go on with it.
func usageOf(verb string) string {
	var out strings.Builder
	in := false
	for _, line := range strings.Split(usageText, "\n") {
		if !strings.HasPrefix(line, "     ") {
			in = strings.HasPrefix(line, "  bctl "+verb+" ")
		}
		if in {
			out.WriteString(line + "\n")
		}
	}
	return out.String()
}

const usageText = `bctl — BeagleTerm CLI tool v%s

Usage:
  bctl exec <command>          Execute a PowerShell command, get JSON output
  bctl var <name>              Read a PowerShell variable value
  bctl list [sessions|jobs]    List active resources
  bctl status                  Terminal status (cwd, git, running state)
  bctl status set|clear|list   This terminal's status-bar items (bctl status help)
  bctl action register|list|run|remove|get|result   Commands in the window's menus and palette, run on
                               this host when the user chooses one (bctl action help)
  bctl agent-here start|new|remove   Start an installed agent in a folder / in a fresh worktree, or remove a
                               worktree, asking first (what the bundled Start an agent, New agent here and
                               Remove this worktree actions run)
  bctl widget <id>             Get widget data by ID
  bctl widget publish <name> --json <doc|-> | --file <path>   Publish a live table, list or chart into the
                                window (replaced in place on each publish); widget pick <name>, remove <name>, list
  bctl report                  Open the problem-report form in the running window
  bctl feedback [text...]      Open the Send feedback form in the running window, filled in with the text;
                                    you review it and pick where it goes. With no window, prints a GitHub issue link
  bctl send <type> <json>      Send an arbitrary message
  bctl op start [--host <uri>] [--cwd <dir>] [--report-to <id|self>] [--end-with-parent] [--rerun] [--once] [--service] [--tag <t>]... [--keep <file>]... [--remove <path>]... [--wait [--timeout <s>]] -- <cmd> [args]   Run a command in the session server;
                                it keeps running after this process exits ("--wait" mirrors its exit code;
                                "--end-with-parent" ends it with its parent instead; "--rerun": run it again by itself
                                if the session server stops while it runs - without it, it stays ended; "--once":
                                never, whatever else is given; "--service": it never ends - a watcher, a feed, a
                                local server - so tman books it as a service, not a queued run; with "--restart always|on-failure|never"
                                and "--name <name>" it is declared instead, as bctl service add does;
                                "--keep": files wanted with its result; "--remove": what it writes outside its own
                                temporary folder and nobody needs after it)
  bctl op start --template <name> [--name <title>] [--cwd <dir>] [--host <uri>] "<task>"   Start an agent template:
                                the host's daemon fills in its command and role, the task is one argument
  bctl serve [list] [<path>] [--json]   What a folder or page can be served with (its web-app config's commands,
                                a static server), as the file explorers' Serve menu shows it; serve run <entry> starts
                                one as an operation there and prints its URL (bctl serve help)
  bctl templates [--json] [--host <uri>]   The agent templates on this host: name, description, command
  bctl shells [--json] [--host <uri>]   The Windows shells a WSL host can open, and why one cannot be:
                                start one with  op start -- windows:pwsh
  (every "op" command takes --host wsl://[Distro] | ssh://[user@]host[:port], or BEAGLE_HOST)
  bctl check list|get|report  Build/test/lint results the daemon recognised: counts, file:line diagnostics,
                                failed tests (bctl check help)
  bctl activity list [--needs-input]   Every live process and what it is doing (waiting on you / working / idle)
  bctl activity status <state> [--msg T] [--progress N] [--id ID] [--kind K] [--app A] [--title T]
                                            From a script: write an OSC 7501 Program Status report to this terminal
                                            (in-band: any host, no daemon connection; the recommended way)
  bctl activity report --state <s>     From an agent hook: say what this terminal is doing (uses BEAGLE_PROCESS_ID)
  bctl activity report --badge k=v     Show a status badge (k=v) on this terminal's dock card and desktop row;
                                            --badge-action k=<id> makes it clickable (a process.badgeClicked event),
                                            --clear-badge k / --clear-badges removes them (at most 4; only your own)
  bctl open [--panel [--new]|--system] [--json] <url>   Open a page on the machine the window is on, where
                                Settings > General > "Open web pages in" says (the system browser unless changed);
                                --panel always opens a BeagleTerm browser panel (reusing one showing the same
                                site unless --new) and prints {"panelId","url","originalUrl","reused",...} as JSON,
                                --system always the system browser. A localhost port of this host is forwarded
                                first. Terminals get BROWSER=bctl on Linux hosts, so "bctl <url>" does
                                the same (bctl open --help)
  bctl claude accounts|profile|card   Your Claude accounts, the browser profile of each, and the card that offers to
                                switch (bctl claude --help)
  bctl port forward <port> [--json]   This host's localhost port at the same number on the window's computer, for as
                                long as this runs; needs no sshd forwarding (bctl port --help)
  bctl browser <verb> [value]  Drive a browser panel in the running window: open, snapshot, click, type, eval, console, network …
                                (bctl browser help lists the verbs; add --panel <id> to pick one). Goes
                                through this host's daemon, so it works from WSL/SSH terminals too
  bctl editor open|list|read|write|save|close [<path|id>] [--line N] [--column N] [--desktop D]
                                Editors in the window, from any host: open a file of this host (relative
                                paths are taken against your cwd), read or replace a buffer (write takes
                                --text or stdin and leaves it unsaved), save, close (refused when unsaved)
  bctl viewer open|list|close [<path|id>]   Viewer overlays (images, video, PDF, markdown …); open --panel shows it beside the terminal
  bctl panel kinds|open|list|read|refresh|close [<kind|id>] [--repo dir] [--process id]
                                Widget panels (git status, log, branches …) bound to a repository
  bctl chat open|list|close [<acp|claude|id>] [--agent copilot|agy|opencode|codex|cursor|<cmd>] [--permission ask|accept-edits|allow-all]   Agent chat overlays
  bctl overlay list|focus [<id>]       Everything shown over a desktop, and bring one forward
  bctl dock list|move|show|hide        The dock: its columns, and moving a terminal to one
  bctl screenshot [--out file.png] [--max-width N] [--desktop D]
                                A PNG of the BeagleTerm window (that window only, never the screen) for
                                diagnosing what it shows; default ./beagleterm-<time>.png, 1600 px wide.
                                The user sees a toast saying who took it. Same as "window screenshot"
                                (these take --desktop <id|name>, --timeout <s> and --host; "<domain> help"
                                lists the verbs. They go through this host's daemon to the window holding
                                your terminal, so they work from WSL/SSH terminals too)
  bctl http [--send [--json]] [--desktop D] <curl args> | curl <line…> | wget <line…>
                                Open the HTTP request panel beside this terminal, filled in from curl- or
                                wget-style arguments (parsed by this host's session server), without
                                sending; --send sends it from this host, --send --json prints the response
                                and opens nothing. A curl or wget you type yourself runs the real program
  bctl resume set [--pid N] [--cwd DIR] -- PROGRAM [ARGS...]   Tell this terminal how to start a program again
                                after the session server restarts (OSC 7577; each word is one argument)
  bctl resume clear [--pid N]   Withdraw it. Both do nothing outside a terminal that offers resume
  bctl resume claude-hook       Claude Code SessionStart hook: records 'claude ... --resume <session>'
  bctl hooks print <claude|codex|gemini>  Print the hook config that makes that AI CLI report to BeagleTerm
  bctl hooks install <claude|codex|gemini> [--dry-run] [--project]   Merge it into that CLI's settings (keeps your config, saves a backup)
  bctl skill print|install [--dry-run] [--project]   Teach Claude Code these commands (writes .claude/skills/bctl/SKILL.md; saves a backup)
  bctl plugin install [--scope user|project|local] [--dry-run]   Install the beagleterm Claude Code plugin (all skills +
                                the MCP server) from files this binary carries; works offline, on any host
  bctl plugin export|path [--dir <path>]   Write the plugin's marketplace out / print where it goes
  bctl agents setup --agent <name>[,...]|all [--scope user|project] [--dry-run]
                                Register the MCP server and skills with those agent CLIs (keeps your config, saves backups)
  bctl secret list|has|run|set|import  Use and add keys the user stored in Settings > Secrets: "secret run [<name>...] -- <cmd>"
                                runs <cmd> with them in its environment (values are never printed)
  bctl op list [--running|--unrepaired]   List operations the session server knows (works with the GUI closed),
                                or those that failed and whose output is still kept
  bctl op get <id>             Read one operation: state, exit code, output tail
  bctl op wait <id> [--timeout <s>]   Block until it ends; exit status is its exit code
                                (122 cut off: the session server stopped while it ran, and it was not run again;
                                124 still running, 125 unknown, 130 cancelled,
                                75 no place on the session server: the run goes on)
  bctl op cancel <id> [--force <clientId>|user]   Stop it; naming an agent holder to override, or asking the user
  bctl op repaired <id>        What made it fail is repaired: remove the output that is kept of it
  bctl term list [--needs-input]       Live terminals on the daemon and their state (JSON)
  bctl term read <id> [--json]         The visible screen as plain text
  bctl term send <id> [--enter] [--] <text> Type text into a terminal (after -- it is all text)
  bctl term key <id> <key>...          Press keys: enter esc tab up down ctrl-c ...
  bctl term wait <id> --until <needs-input|working|idle|exited> [--timeout <s>] [--after-change]
                                (0 reached, 124 timed out, 125 no such terminal)
  bctl term watch <id> [--json] [--styles] [--count N] [--timeout <s>]   Stream a terminal's screen: snapshot, deltas, state, exit
  bctl term kill <id> [--force <clientId>|user]   End a terminal ("user": ask the user in the window)
  bctl term rename <id> <name…>       Name a terminal (every surface shows it; kept by its daemon)
  bctl term split <id> | --off        Show a terminal beside the foreground one (needs the GUI running)
  bctl term split --template <name> [--name <title>] [--cwd <dir>] [--down] "<task>"
                                Start an agent template in a new pane beside this terminal
  bctl desktop list                   This host's desktops (tabs), plus those the window says other hosts own
  bctl desktop new <name…>            A new desktop on this host; a tab appears in the window
  bctl desktop rename <desktop> <name…> | close <desktop> | attach <desktop> | shutdown <desktop>
  bctl desktop move <process> <desktop>   Move a terminal to another desktop (any host's, via the window)
  bctl desktop dock|undock <process> [--size N] [--column C]   Dock (column C: id, position or preview|compact) or pane;  desktop pin <process> [--off]
  bctl desktop focus <desktop|process>    Bring it forward (switches tab only if the window has focus)
  bctl desktop split <process> [--beside <process>] [--down] [--off]
  (term commands take --host like "op")
  bctl shutdown status|announce|cancel   Is this host's session server about to stop or be replaced, and
                                which terminals are still working; announce and cancel are the user's and the
                                operator's (bctl shutdown --help)
  bctl procs leftover [--reap [--pid N]...] | mode [off|report|auto]   Processes this host's terminals'
                                agents left running after they ended, and their clean-up (bctl procs --help)
  bctl containers list|start <name>|stop-idle|setting   Containers this host's session server stops when nobody
                                uses them: why each stays, what was stopped, and starting one again (bctl containers --help)
  bctl cleanup list|run|undo <id|path>|setting   Old transcripts and temporary folders this host's session server cleans up:
                                what a pass would do, why each stays, and putting a transcript back (bctl cleanup --help)
  bctl conversations [--json]   The agent conversations open terminals and chats of this host show or can resume, running
                                or not; fails when it can't be sure that none is missing (bctl conversations --help)
  bctl addon list|add|remove|enable|disable|restart   Programs that start with this host's session server and
                                keep running (a status-bar feed, a watcher): started once, restarted after a crash,
                                stopped and reported after three crashes in ten minutes (bctl addon --help)
  bctl service list|add|stop|start|restart|remove|attach   Long-running programs this host's session server keeps
                                running by a restart rule, through crashes, updates and reboots (bctl service --help)
  bctl events watch|query|emit   What happens on this host's daemon as it happens: terminals starting, changing
                                state, exiting; messages, operations, desktops, panes; custom events (bctl events --help)
  bctl fleet lease|renew|release|status|resources   Take turns on shared machines (E2E boxes): wait for one,
                                hold it while this terminal lives, release it (bctl fleet --help)
  bctl fleet top|reserve|unreserve|cancel   What every machine's tman runs; book capacity before heavy work
  bctl provenance <host> <pid|run-id>   Which terminal (project, agent, pane) started a process or tman run
  bctl tag <proc> team:x role:y   Label a terminal for --select tag:… (bctl tag --help)
  bctl surface pin|post|ask|wait|close|list   Show notes, tables, charts, forms or HTML beside this terminal and
                                collect the user's answer (bctl surface --help)
  bctl notice post|list|withdraw|wait   Post status updates, answers and "your action needed" to this
                                project's notice queue in the window, so they are not lost in scrollback
                                (bctl notice --help)
  bctl backlog add|list|remove|move|pause|resume|limit|retry|source   Queue agent sessions (claude, agy) for a project;
                                this host's session server starts each when there is room (bctl backlog --help)
  bctl branches [merge|drop]    The work of a project that is not on main; bring it there or give it up on record
  bctl proof add <id> <kind> <file>|skip <id> <kind>|list   The video, presentation, report and press release facts a finished
                                backlog item shows for itself (bctl proof --help)
  bctl branches cleanup|undo|setting   What goes once its work is merged, and bringing it back (bctl branches --help)
  bctl worktree show [PATH]     Whose a worktree is, when it ends, and what still needs it
  bctl ask --title <q> [--option id=label[:detail]]... [--recommend id] [--multi|--text|--confirm]
                                Ask the user and print their answer, through the open Program Question
                                Protocol (any terminal that implements it); same as program-ask (--help)
  bctl edit [--wait] <file>   Have the user edit a file in the window and wait until they close it: an
                                $EDITOR for git, crontab and agents (EDITOR="bctl edit --wait");
                                falls back to $PROGRAM_EDIT_EDITOR or vi (bctl edit --help)
  bctl edit --git REV|--against PATH <file>   Offer the user a diff of the file (at a Git revision, or
                                another file, against it)
  bctl project config [--repo <dir>] [--ask-again] [--json]   The repository's BeagleTerm config
                                (.beagleterm/*.kdl) as this host's daemon reads it: files, trust, errors,
                                recognizers (bctl project --help)
  bctl project work [PROJECT] [--refresh] [--json]   The project's open pull requests with their checks, and
                                its open issues, on GitHub, and its worktrack tasks, from one shared read
  bctl project attention [PROJECT [--refresh]] [--json]   What waits for the user, here or in one project, and what
                                an agent should pick up (stuck pull requests, notices, quiet agents)
  bctl project overview [--refresh] [--json]   Every project of this host: what waits, what is under way and how
                                far it is, and what is likely to merge next
  bctl project goals [PROJECT] [--json]   The user's goals and the work under each
  bctl project suggest-goal TITLE | --goal ID   Suggest which goal this terminal's work serves; the user decides
  bctl machines [--json]        The machines work can run on: what is free, what runs and waits there and
                                when it is likely to end or start, and maintenance
  bctl accounts [--json]        What each AI account has left of its limits, when that fills up again and
                                whether it runs out before
  bctl docs [list|view|review] [<file|dir>]   Browse plans and dev docs beside this terminal and review them:
                                Approve / Request changes is written back to the doc (bctl docs --help)
  bctl interview ask|wait|summary|done|close   Ask the user rounds of questions in a page beside this
                                terminal; the answers come back to you (bctl interview --help)
  bctl top [--once] [--json]   Terminals with CPU, memory, project, branch and ports, beside this terminal
  bctl mcp                     MCP server on stdio: these terminals as tools for an agent
                                (claude mcp add beagleterm -- bctl mcp)
  bctl tmux <tmux command>     The tmux personality: split-window, send-keys, capture-pane, list-panes,
                                kill-pane, display-message -p … against this terminal's panes. Terminals
                                find it as "tmux" (TMUX is set), so tmux-driving agents open their panes here.
  bctl paths                   Where BeagleTerm keeps things, and the daemon bctl finds
  bctl formats [--json]        How the user reads dates and times (locale, time zone, clock), for text you write for them
  bctl web start|stop|status|autostart   The optional web host add-on for your other devices (beagle-web, needs
                                the ASP.NET Core runtime): 127.0.0.1 only;
                                start [--port N] [--allow-host <name.ts.net:8443>] [--at-login];
                                --at-login also starts it at every log-in with the same arguments
                                (autostart status|off shows or removes that entry)
  bctl capabilities [--json] [--host <uri>]   This bctl's version and verbs, the session server's
                                version, instance, methods and features, whether a window is reachable, and
                                which features (term watch, msg send --when-ready …) work here
  bctl version                 Print version
  bctl help                   Show this help

Flags:
  --pretty    Pretty-print JSON output
  --session   Specify session ID

Environment:
  BEAGLE_CONTROL_SOCKET  Unix socket path (auto-discovered)
  BEAGLE_CONTROL_KEY     Authentication key (auto-discovered)
  BEAGLE_DAEMON_SOCKET   Session-server socket for "bctl op" (auto-discovered)
  BEAGLE_DAEMON_KEY      Its key, when the daemon wants one
  BEAGLETERM_INSTANCE    Which instance's daemon to find (default: the installed app's)
  PROGRAM_QUESTION_SOCKET, PROGRAM_QUESTION_TOKEN   The Program Question / Edit endpoint (ask, edit)
`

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
		fmt.Fprintf(os.Stderr, "bctl: json encode error: %v\n", err)
		os.Exit(1)
	}
	fmt.Println(string(data))
}

func fatal(msg string) {
	fmt.Fprintf(os.Stderr, "bctl: %s\n", msg)
	os.Exit(exitStatusFor(msg))
}

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"sort"
	"strings"
)

// `bctl capabilities` — what this bctl and the session server it reaches can do, so a client
// (agnt) picks its features up front instead of learning them from failed calls, and can say one clear
// "BeagleTerm session server not reachable".
//
// The core decides; this reports. The daemon answers `server.capabilities` from its own dispatch table
// (every method it serves, and the option-level features its handlers declared beside the methods that
// implement them — ServerCapabilities.cs). The verbs are this binary's own dispatch table (`commands`),
// the MCP tools its own tool list. Nothing here is a second list of what exists; the one table this file
// keeps, cliFeatures, names what each bctl feature NEEDS from the daemon, and a test holds every
// method and daemon feature it names to the daemon's source.

// cliFeature is a bctl feature a client may want to know about before it uses it. It is available
// when this binary has its verb and the daemon serves what it needs.
type cliFeature struct {
	name          string
	verb          string // the bctl command it rides
	method        string // the daemon method it calls
	daemonFeature string // an option of that method the daemon must declare, if any
	desc          string
}

var cliFeatures = []cliFeature{
	{name: "formats", verb: "formats", method: "formats.get",
		desc: "bctl formats --json: the locale, time zone and clock the user reads times in, for text you print on this host"},
	{name: "term.watch", verb: "term", method: "process.watch",
		desc: "bctl term watch <id> --json: stream a terminal's screen, state changes and exit"},
	{name: "msg.send.whenReady", verb: "msg", method: "msg.send", daemonFeature: "msg.send.whenReady",
		desc: "bctl msg send <to> --typed --when-ready: typed once the target is next idle or waiting on input"},
	{name: "msg.deliver", verb: "msg", method: "msg.send", daemonFeature: "msg.deliver",
		desc: "bctl msg deliver --to <pid|processId|name|self> --from-label <tool> -- <text> and msg status: a message into an agent's mailbox, never typed, with a receipt (docs/guides/deliver-to-agent.md)"},
	{name: "msg.remote", verb: "msg", method: "msg.send", daemonFeature: "msg.remote",
		desc: "bctl msg send|deliver host/target and msg peers: processes on every host the BeagleTerm window reaches, carried by the window"},
	{name: "msg.remote.queued", verb: "msg", method: "msg.send", daemonFeature: "delivery.v1",
		desc: "bctl msg send host/target to a host that is away: kept on disk, delivered once when a window is connected to it again (--now refuses instead)"},
	{name: "open.panel.json", verb: "open", method: "window.call",
		desc: "bctl open --panel <url> prints {panelId, url, originalUrl, reused, forwarded}"},
	{name: "browser.navigate", verb: "browser", method: "window.call",
		desc: "bctl browser navigate --panel <id> <url>: point an existing panel at a new address, forwarded"},
	{name: "activity.badges", verb: "activity", method: "process.pressBadge", daemonFeature: "process.reportActivity.badges",
		desc: "bctl activity report --badge k=v [--badge-action k=id]: status badges on the terminal's dock card and desktop row; a click is a process.badgeClicked event"},
	{name: "term.readonly", verb: "term", method: "process.createReadonly", daemonFeature: "process.createReadonly.feed",
		desc: "bctl term create --readonly --from-stdin [--title T] [--desktop D]: a terminal that shows a piped stream, refuses input, and keeps its last screen when the feed ends"},
	{name: "browser.watch", verb: "browser", method: "browser.watch",
		desc: "bctl browser watch --panel <id> --json: stream a browser panel's console, uncaught errors, network and navigations (no cookies, headers or bodies)"},
	{name: "browser.watch.bodies", verb: "browser", method: "browser.watch", daemonFeature: "browser.watch.bodies",
		desc: "bctl browser watch --bodies: also request/response headers and text bodies, credential headers and keys redacted"},
	{name: "events.watch", verb: "events", method: "events.subscribe",
		desc: "bctl events watch: the daemon's event stream (terminals, messages, operations, desktops)"},
	{name: "status.items", verb: "status", method: "status.set",
		desc: "bctl status set <key> <text> [--title T] [--tone ok|warn|bad|info] [--click CMD], status clear <key>, status list: this terminal's items on the window's status bar"},
	{name: "status.items.rich", verb: "status", method: "status.set", daemonFeature: "status.items.rich",
		desc: "bctl status set --icon/--short/--long/--meter/--rich: icons, meters, short and long text, segments with their own tone, tooltip and click, and a formatted tooltip"},
	{name: "ui.actions", verb: "action", method: "action.register",
		desc: "bctl action register|list|run|get|remove|result: commands in the window's folder, project, worktree, host menus and palette, run on this host with the folder's context (docs/features/ui-actions.md)"},
	{name: "shutdown.status", verb: "shutdown", method: "server.shutdownStatus",
		desc: "bctl shutdown status [--json]: is this host's session server about to stop or be replaced, why, how long is left, which terminals are still working"},
	{name: "shutdown.announce", verb: "shutdown", method: "server.announceShutdown",
		desc: "bctl shutdown announce|cancel: warn every terminal and start (or end) the countdown before a stop or replacement; the user's and the operator's, refused to a terminal"},
	{name: "procs.leftover", verb: "procs", method: "leftover.list",
		desc: "bctl procs leftover [--reap]: processes this host's terminals' agents left running after they ended, what the server ended by itself, and ending the rest"},
	{name: "containers", verb: "containers", method: "container.list",
		desc: "bctl containers list|start <name>: the containers this host's session server stops when nobody uses them, why each stays, and starting one it stopped"},
	{name: "conversations", verb: "conversations", method: "conversations.list",
		desc: "bctl conversations --json: the agent conversations open terminals and chats of this host show or can resume, running or not, with {complete} saying whether any could be missing"},
	{name: "cleanup", verb: "cleanup", method: "cleanup.list",
		desc: "bctl cleanup [list [path]]: the old transcripts and temporary folders this host's session server cleans up, what a pass would do, why each stays and what was freed"},
	{name: "proof", verb: "proof", method: "proof.begin",
		desc: "bctl proof add|skip|list: hand in the video, presentation, report or press release facts that show a finished backlog item's work"},
	{name: "branches.cleanup", verb: "branches", method: "mergedCleanup.list",
		desc: "bctl branches cleanup|undo|setting: the worktrees and branches this host's session server removes once their work is merged, why others stay, and bringing one back"},
	{name: "worktree.show", verb: "worktree", method: "lifetime.show",
		desc: "bctl worktree show [path] [--json]: whose a worktree is, when it ends, and what still needs it, as put down before it was made"},
	{name: "addons", verb: "addon", method: "addon.list",
		desc: "bctl addon list|add|remove|enable|disable|restart: programs that start with this host's session server, once, restarted after a crash and stopped after a crash loop; a change asks the user; list --all shows everything hooked up"},
	{name: "services", verb: "service", method: "service.list",
		desc: "bctl service list|add|stop|start|restart|remove|attach: long-running programs this host's session server keeps running by a restart rule, through crashes, updates and reboots; a change asks the user"},
}

// capabilitiesReport is what `bctl capabilities --json` prints and the MCP tool returns.
type capabilitiesReport struct {
	Version  string          `json:"version"`  // this bctl
	Verbs    []string        `json:"verbs"`    // its commands
	MCPTools []string        `json:"mcpTools"` // what `bctl mcp` lists
	Daemon   daemonReport    `json:"daemon"`
	Window   windowReport    `json:"window"`
	Features map[string]bool `json:"features"` // cliFeatures, each true when it works against this daemon
}

type daemonReport struct {
	Reachable  bool     `json:"reachable"`
	Host       string   `json:"host,omitempty"` // --host, when one was named
	Version    *string  `json:"version"`
	InstanceID *string  `json:"instanceId"`
	Instance   *string  `json:"instance"`
	PID        *int     `json:"pid"`
	Methods    []string `json:"methods"`  // null: unknown (unreachable, or a daemon older than server.capabilities)
	Features   []string `json:"features"` // likewise
	Error      string   `json:"error,omitempty"`
}

type windowReport struct {
	// Whether a BeagleTerm window is subscribed to that daemon, so window verbs (editor, browser,
	// open --panel) have somewhere to go. False when the daemon is unreachable or cannot say.
	Reachable bool `json:"reachable"`
}

// daemonCapabilities is the daemon's server.capabilities reply.
type daemonCapabilities struct {
	Version    string   `json:"version"`
	InstanceID string   `json:"instanceId"`
	Instance   string   `json:"instance"`
	PID        int      `json:"pid"`
	Window     bool     `json:"window"`
	Methods    []string `json:"methods"`
	Features   []string `json:"features"`
}

// buildCapabilities asks c (nil when connecting failed with connErr) and assembles the report.
func buildCapabilities(c caller, connErr error, host string) capabilitiesReport {
	r := capabilitiesReport{Version: version, Verbs: commandNames(), MCPTools: mcpToolNames(),
		Daemon: daemonReport{Host: host}, Features: map[string]bool{}}
	if c == nil {
		if connErr != nil {
			r.Daemon.Error = connErr.Error()
		}
	} else if raw, err := c.Call("server.capabilities", map[string]any{}); err == nil {
		var d daemonCapabilities
		if jerr := json.Unmarshal(raw, &d); jerr != nil {
			r.Daemon.Reachable, r.Daemon.Error = true, "unreadable server.capabilities reply: "+jerr.Error()
		} else {
			r.Daemon = daemonReport{Reachable: true, Host: host, Version: &d.Version, InstanceID: &d.InstanceID,
				Instance: &d.Instance, PID: &d.PID, Methods: nonNil(d.Methods), Features: nonNil(d.Features)}
			r.Window.Reachable = d.Window
		}
	} else if rpcErr := (*RPCError)(nil); errors.As(err, &rpcErr) && rpcErr.Code == -32601 {
		// A daemon from before server.capabilities: reachable, but it cannot say what it serves.
		r.Daemon.Reachable = true
		r.Daemon.Error = "this session server is older than server.capabilities; reconnect from the window to update it"
		if hraw, herr := c.Call("health", map[string]any{}); herr == nil {
			var h struct {
				InstanceID *string `json:"instanceId"`
				PID        *int    `json:"pid"`
			}
			if json.Unmarshal(hraw, &h) == nil {
				r.Daemon.InstanceID, r.Daemon.PID = h.InstanceID, h.PID
			}
		}
	} else {
		r.Daemon.Error = err.Error()
	}

	methods, features := set(r.Daemon.Methods), set(r.Daemon.Features)
	for _, f := range cliFeatures {
		ok := findCommand(f.verb) != nil && methods[f.method]
		if f.daemonFeature != "" {
			ok = ok && features[f.daemonFeature]
		}
		r.Features[f.name] = ok
	}
	return r
}

func nonNil(s []string) []string {
	if s == nil {
		return []string{}
	}
	return s
}

func set(s []string) map[string]bool {
	m := make(map[string]bool, len(s))
	for _, v := range s {
		m[v] = true
	}
	return m
}

func mcpToolNames() []string {
	var names []string
	for _, t := range mcpTools() {
		names = append(names, t.Name)
	}
	sort.Strings(names)
	return names
}

// writeCapabilitiesText is the report for a person.
func writeCapabilitiesText(out io.Writer, r capabilitiesReport) {
	fmt.Fprintf(out, "bctl %s\n", r.Version)
	d := r.Daemon
	where := "session server"
	if d.Host != "" {
		where += " on " + d.Host
	}
	switch {
	case !d.Reachable:
		fmt.Fprintf(out, "%s: NOT REACHABLE (%s)\n", where, d.Error)
	case d.Version == nil:
		fmt.Fprintf(out, "%s: reachable (%s)\n", where, d.Error)
	default:
		fmt.Fprintf(out, "%s: reachable, version %s, instance %s, id %s, pid %d, %d methods\n",
			where, *d.Version, *d.Instance, *d.InstanceID, *d.PID, len(d.Methods))
	}
	if r.Window.Reachable {
		fmt.Fprintln(out, "window: reachable")
	} else {
		fmt.Fprintln(out, "window: not reachable through this session server")
	}
	fmt.Fprintln(out, "features:")
	for _, f := range cliFeatures {
		mark := "no "
		if r.Features[f.name] {
			mark = "yes"
		}
		fmt.Fprintf(out, "  %-20s %s  %s\n", f.name, mark, f.desc)
	}
	fmt.Fprintf(out, "verbs: %s\n", strings.Join(r.Verbs, " "))
}

const capabilitiesUsage = `Usage: bctl capabilities [--json] [--host <uri>]

What this bctl and the session server it reaches can do: bctl's version, verbs and MCP tools;
the session server's version, instance, methods and declared features; whether a window is reachable
through it; and which features (term.watch, msg.send.whenReady, open.panel.json, browser.navigate,
events.watch) work here. Exits 0 even when the session server is unreachable — read daemon.reachable.`

// cmdCapabilities implements `bctl capabilities [--json] [--host <uri>]`.
func cmdCapabilities(args []string) {
	host, rest := takeHostFlag(args)
	asJSON := false
	for _, a := range rest {
		switch a {
		case "--json":
			asJSON = true
		case "--help", "-h", "help":
			fmt.Println(capabilitiesUsage)
			return
		default:
			fatal(fmt.Sprintf("capabilities does not take %s (bctl capabilities --help)", a))
		}
	}
	var c caller
	client, err := connectForOp(host)
	if err == nil {
		c = client
		defer client.Close()
	}
	r := buildCapabilities(c, err, host)
	if asJSON {
		outputJSON(r, false)
		return
	}
	writeCapabilitiesText(os.Stdout, r)
}

// capabilitiesMCPTool exposes the same report to an agent.
func capabilitiesMCPTool() mcpTool {
	return mcpTool{
		Name: "beagleterm_capabilities",
		Description: "What BeagleTerm can do here, before you rely on it: bctl's version, verbs and MCP tools; whether the " +
			"session server is reachable, its version, instance, methods and features; whether a window is reachable; and " +
			"which features (term.watch, msg.send.whenReady, open.panel.json, browser.navigate, events.watch) work. " +
			"Same as `bctl capabilities --json`.",
		InputSchema: schema(nil),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			host := strArg(a, "host")
			var c caller
			client, err := s.dial(host)
			if err == nil {
				c = client
				defer client.Close()
			}
			out, merr := json.Marshal(buildCapabilities(c, err, host))
			return string(out), merr
		},
	}
}

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
)

// `bctl serve` (docs/features/serve.md): what a folder or page on a host can be served with — the same answer the
// file explorers' Serve menu shows, because both ask the daemon's serve.detect — and starting one of them as an
// operation in that folder. The detection is the daemon's; this only lists and starts.

func init() { declareTargets("serve", map[string]int{"run": 1}, "--host") }

type serveRunning struct {
	ProcessID string `json:"processId"`
	Name      string `json:"name"`
	Ports     []int  `json:"ports"`
}

type serveEntry struct {
	ID        string        `json:"id"`
	Label     string        `json:"label"`
	Source    string        `json:"source"`
	Command   *string       `json:"command"`
	Args      []string      `json:"args"`
	Display   string        `json:"display"`
	Title     string        `json:"title"`
	ServeLike bool          `json:"serveLike"`
	URL       string        `json:"url"`
	Port      int           `json:"port"`
	Reason    string        `json:"reason"`
	Running   *serveRunning `json:"running"`
}

type serveDetect struct {
	Path        string       `json:"path"`
	Directory   string       `json:"directory"`
	IsDirectory bool         `json:"isDirectory"`
	Static      *serveEntry  `json:"static"`
	Commands    []serveEntry `json:"commands"`
	Notes       []string     `json:"notes"`
}

type serveOptions struct {
	sub, entry, path string
	json, pretty     bool
	noWait           bool
	timeoutSec       int
}

func serveUsage() string {
	return `Usage:
  bctl serve [list] [<path>] [--host <uri>] [--json]   What a folder (or an .html/.svg page) can be served with:
                                 its web-app config's commands (package.json scripts, deno tasks, Procfile, Django,
                                 .NET web, Makefile dev/serve targets) and a static server; marks what already runs
  bctl serve run <entry> [<path>] [--host <uri>] [--no-wait] [--timeout <s>]   Start one (an id or label from
                                 the list, or "static") as an operation in that folder; waits until it listens and
                                 prints its URL (open it with: bctl open --panel <url>). One already running is
                                 not started again. A server comes back by itself after the session server
                                 stopped; any other script (build, deploy) does not`
}

func parseServeArgs(args []string) (serveOptions, error) {
	o := serveOptions{sub: "list", timeoutSec: 60}
	var words []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case a == "--json":
			o.json = true
		case a == "--pretty":
			o.json, o.pretty = true, true
		case a == "--no-wait":
			o.noWait = true
		case a == "--timeout" || strings.HasPrefix(a, "--timeout="):
			v, ok := strings.CutPrefix(a, "--timeout=")
			if !ok {
				if i+1 >= len(args) {
					return o, errors.New("serve: --timeout needs a number of seconds")
				}
				i++
				v = args[i]
			}
			var n int
			if _, err := fmt.Sscanf(v, "%d", &n); err != nil || n <= 0 || n > 180 {
				return o, errors.New("serve: --timeout must be 1..180 seconds")
			}
			o.timeoutSec = n
		case strings.HasPrefix(a, "--"):
			return o, fmt.Errorf("serve: unknown flag %q", a)
		default:
			words = append(words, a)
		}
	}
	if len(words) > 0 && (words[0] == "list" || words[0] == "run") {
		o.sub, words = words[0], words[1:]
	}
	if o.sub == "run" {
		if len(words) == 0 {
			return o, errors.New("serve run: name the entry to start (an id or label from bctl serve list, or static)")
		}
		o.entry, words = words[0], words[1:]
	}
	if len(words) > 1 {
		return o, fmt.Errorf("serve: one path at most, got %q", strings.Join(words, " "))
	}
	if len(words) == 1 {
		o.path = words[0]
	}
	return o, nil
}

// pickServeEntry finds the entry a user named: an exact id, else a label (the script name), else "static".
func pickServeEntry(d serveDetect, name string) (serveEntry, error) {
	if (name == "static" || (d.Static != nil && name == d.Static.ID)) && d.Static != nil {
		if d.Static.Command == nil {
			return serveEntry{}, errors.New(d.Static.Reason)
		}
		return *d.Static, nil
	}
	for _, c := range d.Commands {
		if c.ID == name {
			return c, nil
		}
	}
	var byLabel []serveEntry
	for _, c := range d.Commands {
		if c.Label == name {
			byLabel = append(byLabel, c)
		}
	}
	switch len(byLabel) {
	case 1:
		return byLabel[0], nil
	case 0:
		return serveEntry{}, fmt.Errorf("nothing named %q to serve in %s (bctl serve list shows what there is)", name, d.Directory)
	default:
		var ids []string
		for _, c := range byLabel {
			ids = append(ids, c.ID)
		}
		return serveEntry{}, fmt.Errorf("%q names %d entries; give one of: %s", name, len(byLabel), strings.Join(ids, ", "))
	}
}

// isServer says whether an entry is a server, which is meant to keep running and so is started again after the
// session server stopped. The daemon marks those (serveLike), and the static server is one by what it is. serve.detect
// lists a project's other scripts too (build, deploy): those are commands, and a command never runs again by itself.
func (d serveDetect) isServer(e serveEntry) bool {
	return e.ServeLike || (d.Static != nil && e.ID == d.Static.ID)
}

func writeServeList(w io.Writer, d serveDetect) {
	fmt.Fprintf(w, "%s\n", d.Directory)
	if d.Static == nil && len(d.Commands) == 0 {
		fmt.Fprintln(w, "  nothing to serve here")
	}
	row := func(e serveEntry, what string) {
		state := ""
		if e.Running != nil {
			state = "  [running " + e.Running.ProcessID
			if len(e.Running.Ports) > 0 {
				state += fmt.Sprintf(" :%d", e.Running.Ports[0])
			}
			state += "]"
		}
		fmt.Fprintf(w, "  %-22s %s%s\n", e.ID, what, state)
	}
	if d.Static != nil {
		if d.Static.Command == nil {
			fmt.Fprintf(w, "  %-22s (unavailable: %s)\n", "static", d.Static.Reason)
		} else {
			row(*d.Static, d.Static.Display+"  -> "+d.Static.URL)
		}
	}
	for _, c := range d.Commands {
		row(c, c.Display)
	}
	for _, n := range d.Notes {
		fmt.Fprintf(w, "  note: %s\n", n)
	}
}

// servePath is the path to ask about: the current directory by default; on this machine made absolute, on a named
// host sent as given (it is that host's path, and the daemon refuses one that is not absolute).
func servePath(path, host string) (string, error) {
	if path == "" && host != "" {
		return "", errors.New("serve --host needs the folder's absolute path on that host")
	}
	if path == "" {
		path = "."
	}
	if host != "" {
		return path, nil
	}
	return filepath.Abs(path)
}

func cmdServe(args []string) {
	if len(args) > 0 && (args[0] == "help" || args[0] == "--help" || args[0] == "-h") {
		fmt.Fprintln(os.Stderr, serveUsage())
		return
	}
	host, rest := takeHostFlag(args)
	o, err := parseServeArgs(rest)
	if err != nil {
		fatal(err.Error() + "\n" + serveUsage())
	}
	path, err := servePath(o.path, host)
	if err != nil {
		fatal(err.Error())
	}
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	if o.sub == "list" {
		raw, err := client.Call("serve.detect", map[string]any{"path": path})
		if err != nil {
			fatal(err.Error())
		}
		if o.json {
			outputJSON(json.RawMessage(raw), o.pretty)
			return
		}
		var d serveDetect
		if err := json.Unmarshal(raw, &d); err != nil {
			fatal("the daemon's serve answer could not be read: " + err.Error())
		}
		writeServeList(os.Stdout, d)
		return
	}
	result, err := serveRun(client, path, o.entry, !o.noWait, o.timeoutSec)
	if err != nil {
		fatal(err.Error())
	}
	outputJSON(result, o.pretty)
}

// serveDetectAt asks the daemon what path can be served with.
func serveDetectAt(c caller, path string) (serveDetect, json.RawMessage, error) {
	raw, err := c.Call("serve.detect", map[string]any{"path": path})
	if err != nil {
		return serveDetect{}, nil, err
	}
	var d serveDetect
	if err := json.Unmarshal(raw, &d); err != nil {
		return serveDetect{}, nil, errors.New("the daemon's serve answer could not be read: " + err.Error())
	}
	return d, raw, nil
}

// serveRun starts the entry named in path's folder as an operation — or reports the one already running — and,
// when wait is set, waits (bounded) until it listens. Shared by `bctl serve run` and the serve_run MCP tool,
// so it never exits.
func serveRun(c caller, path, name string, wait bool, timeoutSec int) (map[string]any, error) {
	d, _, err := serveDetectAt(c, path)
	if err != nil {
		return nil, err
	}
	entry, err := pickServeEntry(d, name)
	if err != nil {
		return nil, err
	}
	result := map[string]any{"entry": entry.ID, "display": entry.Display, "directory": d.Directory}
	if entry.Running != nil {
		result["alreadyRunning"] = true
		result["processId"] = entry.Running.ProcessID
		if len(entry.Running.Ports) > 0 {
			result["url"] = fmt.Sprintf("http://localhost:%d/", entry.Running.Ports[0])
		}
		return result, nil
	}
	opID, processID, err := startSpawn(c, spawnSpec{cwd: d.Directory, command: append([]string{*entry.Command}, entry.Args...), title: entry.Title,
		longLived: true, rerun: d.isServer(entry)})
	if err != nil {
		return nil, err
	}
	result["operationId"], result["processId"] = opID, processID
	if !wait {
		return result, nil
	}
	params := map[string]any{"path": path, "entryId": entry.ID, "timeoutMs": timeoutSec * 1000}
	if entry.Port > 0 {
		params["port"] = entry.Port
	}
	if waited, err := c.Call("serve.waitListening", params); err == nil {
		var w struct {
			Listening bool   `json:"listening"`
			Ports     []int  `json:"ports"`
			Reason    string `json:"reason"`
		}
		if json.Unmarshal(waited, &w) == nil {
			result["listening"] = w.Listening
			if w.Reason != "" {
				result["reason"] = w.Reason
			}
			result["url"] = serveURL(entry, w.Ports)
		}
	}
	return result, nil
}

// serveMCPTools are `bctl serve` for an agent: list what a folder can be served with, and start one.
func serveMCPTools() []mcpTool {
	pathProp := str("The folder (or .html/.svg page), absolute on the host that has it.")
	hostProp := str("A connected host's URI (wsl://..., ssh://...); omit for this terminal's own host.")
	return []mcpTool{
		{
			Name: "serve_list",
			Description: "What a folder (or an .html/.svg page) can be served with, as BeagleTerm's host detects it: its web-app " +
				"config's commands (package.json scripts with the lockfile's package manager, deno tasks, Procfile, Django, " +
				"FastAPI/Flask, .NET web, Rust web servers, Makefile dev/serve targets) and a static server, each with what " +
				"already runs marked (running.processId and ports). The same list the file explorers' Serve menu shows.",
			InputSchema: schema(map[string]map[string]any{"path": pathProp, "host": hostProp}, "path"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				path, err := requireStr(a, "path")
				if err != nil {
					return "", err
				}
				return s.withClient(a, func(c *Client) (string, error) {
					_, raw, err := serveDetectAt(c, path)
					if err != nil {
						return "", err
					}
					return string(raw), nil
				})
			},
		},
		{
			Name: "serve_run",
			Description: "Start one entry from serve_list (its id, its label such as \"dev\", or \"static\") as an operation in that " +
				"folder, wait until it listens and return its url, operationId and processId. One already running is not started " +
				"again (alreadyRunning: true, with its url). A server comes back by itself after the session server stopped; any " +
				"other script (build, deploy) does not. Then show the page with the ui tool's browser domain or " +
				"`bctl open --panel <url>`.",
			InputSchema: schema(map[string]map[string]any{
				"path":    pathProp,
				"entry":   str("An id or label from serve_list, or \"static\"."),
				"no_wait": flag("Return as soon as it starts, without waiting for it to listen."),
				"timeout": num("Seconds to wait for it to listen (1-180, default 60)."),
				"host":    hostProp,
			}, "path", "entry"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				path, err := requireStr(a, "path")
				if err != nil {
					return "", err
				}
				entry, err := requireStr(a, "entry")
				if err != nil {
					return "", err
				}
				timeout := int(numArg(a, "timeout", 60))
				if timeout < 1 || timeout > 180 {
					return "", errors.New("serve_run: timeout must be 1..180 seconds")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					result, err := serveRun(c, path, entry, !boolArg(a, "no_wait"), timeout)
					if err != nil {
						return "", err
					}
					out, _ := json.Marshal(result)
					return string(out), nil
				})
			},
		},
	}
}

// serveURL is where a started entry is reached: the static server's own page, else the first port it listens on.
func serveURL(e serveEntry, ports []int) string {
	if e.URL != "" {
		return e.URL
	}
	if len(ports) == 0 {
		return ""
	}
	return fmt.Sprintf("http://localhost:%d/", ports[0])
}

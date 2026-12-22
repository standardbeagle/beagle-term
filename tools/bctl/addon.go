package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
	"text/tabwriter"
)

// bctl addon …: the add-ons that start with this host's session server (docs/features/addons.md). The daemon
// owns them — it reads and writes addons.kdl, starts each once, restarts a crashed one and stops a crash loop
// (Addons/AddonSupervisor.cs); this file only asks and prints, as Settings > Add-ons does.

const addonUsage = `bctl addon — programs that start with this host's session server

  bctl addon list [--json]
        Each add-on: on or off, its state (running, backoff, crash-loop, missing, disabled …), its process,
        and its last error.
  bctl addon add <name> [--off] [--direct] [--cores N] [--mem MB] [--on <machine>] [--replace] -- <command> [args...]
        Declare one: it starts now and with every server from now on, once (a copy still running after a
        restart or live upgrade is taken back, never doubled). Where tman runs work it starts as a service
        booking (tman run --service, 0.05 cores and 128 MB unless --cores/--mem say otherwise); --direct starts
        it as is. --on names the machine it runs on when one addons.kdl is shared (default: this host).
        --off adds it turned off. --replace replaces an add-on of that name.
  bctl addon remove <name>            Remove it; a running copy is ended.
  bctl addon enable|disable <name>    Turn it on (starting over after a crash loop or a missing command) or off.
  bctl addon restart <name>           End the running copy and start it again now.
A crashed add-on is started again after 5 s, 10 s, 20 s … up to 5 min; three crashes in ten minutes stop it,
and the Inbox says so with its last output. Every command takes --host wsl://[Distro] | ssh://[user@]host[:port].`

func init() {
	declareTargets("addon", map[string]int{"add": 1, "remove": 1, "enable": 1, "disable": 1, "restart": 1})
}

// addonEntry is one add-on as the daemon lists it.
type addonEntry struct {
	Name          string `json:"name"`
	Command       string `json:"command"`
	Host          string `json:"host"`
	Enabled       bool   `json:"enabled"`
	Service       bool   `json:"service"`
	State         string `json:"state"`
	ProcessID     string `json:"processId"`
	StartedAt     string `json:"startedAt"`
	RetryAt       string `json:"retryAt"`
	LastError     string `json:"lastError"`
	LastErrorAt   string `json:"lastErrorAt"`
	LastOutput    string `json:"lastOutput"`
	RecentCrashes int    `json:"recentCrashes"`
}

func addonRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	if rpc.Code == -32601 {
		return "this host's session server is older than add-ons (update BeagleTerm, or reconnect from the window to update it)"
	}
	return rpc.Message
}

// parseAddonAdd reads `addon add`'s words and flags into the daemon's addon.add params.
func parseAddonAdd(args []string) (map[string]any, error) {
	params := map[string]any{}
	var words, command []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		value := func() (string, error) {
			if i+1 >= len(args) {
				return "", fmt.Errorf("%s needs a value", a)
			}
			i++
			return args[i], nil
		}
		switch a {
		case "--":
			command = args[i+1:]
			i = len(args)
		case "--off", "--disabled":
			params["enabled"] = false
		case "--direct":
			params["service"] = false
		case "--replace":
			params["replace"] = true
		case "--cores":
			v, err := value()
			if err != nil {
				return nil, err
			}
			f, err := strconv.ParseFloat(v, 64)
			// The daemon's booking bounds (LaunchBooking.Service): it refuses anything outside them as bad-booking.
			if err != nil || f < 0.01 || f > 4 {
				return nil, fmt.Errorf("--cores takes a number of cores from 0.01 to 4 (e.g. 0.05)")
			}
			params["cores"] = f
		case "--mem":
			v, err := value()
			if err != nil {
				return nil, err
			}
			n, err := strconv.Atoi(v)
			if err != nil || n < 16 || n > 4096 {
				return nil, fmt.Errorf("--mem takes megabytes, 16 to 4096")
			}
			params["mem"] = n
		case "--on":
			v, err := value()
			if err != nil {
				return nil, err
			}
			if strings.TrimSpace(v) == "" {
				return nil, fmt.Errorf("--on needs a machine name")
			}
			params["host"] = v
		default:
			if strings.HasPrefix(a, "--") {
				return nil, fmt.Errorf("unknown flag %s (bctl addon --help)", a)
			}
			words = append(words, a)
		}
	}
	if len(words) != 1 {
		return nil, errors.New("addon add needs one name, then -- and the command")
	}
	if len(command) == 0 || strings.TrimSpace(command[0]) == "" {
		return nil, errors.New("addon add needs the command after --")
	}
	params["name"] = words[0]
	params["command"] = command[0]
	params["args"] = append([]string{}, command[1:]...)
	return params, nil
}

func runAddon(c caller, sub string, args []string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "bctl: "+format+"\n", a...)
		return 1
	}
	var method string
	var params map[string]any
	switch sub {
	case "list", "ls":
		if len(args) != 0 {
			return fail("addon list takes no words")
		}
		method, params = "addon.list", map[string]any{}
	case "add":
		p, err := parseAddonAdd(args)
		if err != nil {
			return fail("%s", err)
		}
		method, params = "addon.add", p
	case "remove", "rm", "enable", "disable", "restart":
		if len(args) != 1 || strings.HasPrefix(args[0], "--") {
			return fail("addon %s needs exactly one add-on name", sub)
		}
		if sub == "rm" {
			sub = "remove"
		}
		method, params = "addon."+sub, map[string]any{"name": args[0]}
	default:
		return fail("addon: unknown subcommand %q (bctl addon --help)", sub)
	}
	raw, err := c.Call(method, params)
	if err != nil {
		return fail("%s", addonRefusalText(err))
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	switch method {
	case "addon.list":
		var r struct {
			Addons   []addonEntry `json:"addons"`
			Problems []string     `json:"problems"`
			Path     string       `json:"path"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprint(out, formatAddons(r.Addons, r.Problems, r.Path))
	case "addon.remove":
		fmt.Fprintf(out, "removed %s\n", params["name"])
	default:
		var r struct {
			Addon addonEntry `json:"addon"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprint(out, formatAddons([]addonEntry{r.Addon}, nil, ""))
	}
	return 0
}

// formatAddons is `addon list`'s table, then each add-on's last error and the file's problems.
func formatAddons(list []addonEntry, problems []string, path string) string {
	var b strings.Builder
	if len(list) == 0 {
		b.WriteString("No add-ons on this host.")
		if path != "" {
			fmt.Fprintf(&b, " Add one with bctl addon add, or in %s.", path)
		}
		b.WriteString("\n")
	} else {
		w := tabwriter.NewWriter(&b, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "NAME\tON\tSTATE\tPROCESS\tCOMMAND")
		for _, a := range list {
			on := "off"
			if a.Enabled {
				on = "on"
			}
			state := a.State
			if a.State == "backoff" && a.RetryAt != "" {
				state += " (again at " + a.RetryAt + ")"
			}
			fmt.Fprintf(w, "%s\t%s\t%s\t%s\t%s\n", a.Name, on, state, dash(shortID(a.ProcessID)), clip(cleanLine(a.Command), 70))
		}
		_ = w.Flush()
		for _, a := range list {
			if a.LastError != "" {
				fmt.Fprintf(&b, "%s: last error: %s\n", a.Name, cleanLine(a.LastError))
			}
		}
	}
	for _, p := range problems {
		fmt.Fprintf(&b, "problem: %s\n", cleanLine(p))
	}
	return b.String()
}

func cmdAddon(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, addonUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	// --json before the command's own -- only: after it, every word is the add-on's.
	asJSON := false
	if cut := indexOf(rest, "--"); cut < 0 {
		asJSON = hasFlag(rest, "--json")
		rest = dropFlag(rest, "--json")
	} else if hasFlag(rest[:cut], "--json") {
		asJSON = true
		rest = append(dropFlag(rest[:cut], "--json"), rest[cut:]...)
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runAddon(c, args[0], rest, asJSON, os.Stdout, os.Stderr))
}

func indexOf(list []string, word string) int {
	for i, w := range list {
		if w == word {
			return i
		}
	}
	return -1
}

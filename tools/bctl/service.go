package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"text/tabwriter"
)

// bctl service …: the long-running programs this host's session server keeps running by a restart rule
// (docs/features/services.md). The daemon owns them — it reads and writes services.kdl, starts each once and
// decides every restart (Addons/AddonSupervisor.cs); this file only asks and prints.

const serviceUsage = `bctl service — long-running programs this host's session server keeps running

  bctl service list [--json]          Each service: its state, restart rule, terminal, command and last error.
  bctl service add <name> [--restart always|on-failure|never] [--cwd <dir>] [--secret NAME]... [--about TEXT]
                   [--cores N] [--mem MB] [--direct] [--off] [--on <machine>] [--replace] [--outside]
                   -- <command> [args...]
        Declare one: it starts now, and again after a crash, a server restart, a live upgrade and a reboot, never
        twice at once. --restart says when it starts again: always (the default), on-failure (not after exit code 0),
        never (one run each time you start it). It runs in this directory unless --cwd names another (with --host:
        in the home directory there). --secret gives it a secret from Settings > Secrets by name. --cores and --mem
        are what tman books for it, --direct starts it without a booking, --off declares it stopped.
        --outside: something else restarts it, and BeagleTerm only shows it; nothing is started here.
  bctl service stop <name>            End it. It stays stopped, also after a server restart, until you start it.
  bctl service start <name>           Start it, also after a crash loop or an end.
  bctl service restart <name>         End the running copy and start it again now.
  bctl service remove <name>          End it and forget it.
  bctl service attach <name> [<%N|id|name>]  For --outside: the terminal it runs in now (default: this one), which is
                                      this terminal or one it started.
A crashed service is started again after 5 s, 10 s, 20 s … up to 5 min; three crashes in ten minutes stop it, with one
notice. add, remove, stop and start from a terminal ask you in the BeagleTerm window (60 s; anything but Allow
declines). Every command takes --host wsl://[Distro] | ssh://[user@]host[:port].`

var restartRules = []string{"always", "on-failure", "never"}

func init() {
	callerTokenMethods = append(callerTokenMethods, "service.") // the daemon asks the user on the calling terminal
	declareTargets("service", map[string]int{"add": 1, "remove": 1, "stop": 1, "start": 1, "restart": 1, "attach": 1})
}

// serviceEntry is one service as the daemon lists it.
type serviceEntry struct {
	Name         string `json:"name"`
	Command      string `json:"command"`
	Restart      string `json:"restart"`
	SupervisedBy string `json:"supervisedBy"`
	State        string `json:"state"`
	ProcessID    string `json:"processId"`
	RetryAt      string `json:"retryAt"`
	LastError    string `json:"lastError"`
}

func isRestartRule(rule string) bool {
	for _, r := range restartRules {
		if r == rule {
			return true
		}
	}
	return false
}

// parseServiceAdd reads `service add`'s words and flags into the daemon's service.add params.
func parseServiceAdd(args []string) (map[string]any, error) {
	params := map[string]any{}
	var words, command []string
	for i := 0; i < len(args); i++ {
		flag, value, inline := strings.Cut(args[i], "=")
		if !strings.HasPrefix(flag, "--") {
			flag, inline = args[i], false
		}
		if flag == "--" {
			command = args[i+1:]
			break
		}
		switch flag {
		case "--restart", "--cwd", "--secret", "--about", "--cores", "--mem", "--on":
			if !inline {
				if i+1 >= len(args) || args[i+1] == "--" {
					return nil, fmt.Errorf("%s needs a value", flag)
				}
				i++
				value = args[i]
			}
			if strings.TrimSpace(value) == "" {
				return nil, fmt.Errorf("%s needs a value", flag)
			}
		default:
			if inline {
				return nil, fmt.Errorf("unknown flag %s (bctl service --help)", args[i])
			}
		}
		switch flag {
		case "--restart":
			if !isRestartRule(value) {
				return nil, fmt.Errorf("--restart is %s", strings.Join(restartRules, ", "))
			}
			params["restart"] = value
		case "--cwd":
			params["cwd"] = value
		case "--about":
			params["about"] = value
		case "--on":
			params["host"] = value
		case "--secret":
			list, _ := params["secrets"].([]string)
			params["secrets"] = append(list, value)
		case "--cores":
			f, err := strconv.ParseFloat(value, 64)
			// The daemon's booking bounds (LaunchBooking.Service), as for an add-on.
			if err != nil || !(f >= 0.01 && f <= 4) {
				return nil, errors.New("--cores takes a number of cores from 0.01 to 4 (e.g. 0.5)")
			}
			params["cores"] = f
		case "--mem":
			n, err := strconv.Atoi(value)
			if err != nil || n < 16 || n > 4096 {
				return nil, errors.New("--mem takes megabytes, 16 to 4096")
			}
			params["mem"] = n
		case "--direct":
			params["booking"] = false
		case "--off":
			params["enabled"] = false
		case "--replace":
			params["replace"] = true
		case "--outside":
			params["supervisedBy"] = "outside"
		default:
			if strings.HasPrefix(flag, "--") {
				return nil, fmt.Errorf("unknown flag %s (bctl service --help)", flag)
			}
			words = append(words, flag)
		}
	}
	if len(words) != 1 {
		return nil, errors.New("service add needs one name, then -- and the command")
	}
	if len(command) == 0 || strings.TrimSpace(command[0]) == "" {
		return nil, errors.New("service add needs the command after --")
	}
	params["name"] = words[0]
	params["command"] = command[0]
	params["args"] = append([]string{}, command[1:]...)
	return params, nil
}

// placeService gives a declaration its folder: on this machine the one named, or this one; a remote host's is its own.
func placeService(params map[string]any, host string) error {
	cwd, _ := params["cwd"].(string)
	if host != "" || cwd == "~" || strings.HasPrefix(cwd, "~/") {
		return nil
	}
	abs, err := filepath.Abs(cwd) // of "": the current directory
	if err != nil {
		return err
	}
	params["cwd"] = abs
	return nil
}

func serviceRefusal(err error) error {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err
	}
	if rpc.Code == -32601 {
		return errors.New("this host's session server is older than services (update BeagleTerm, or reconnect from the window to update it)")
	}
	return errors.New(rpc.Message)
}

func runService(c caller, sub string, args []string, host string, asJSON bool, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	params := map[string]any{}
	switch sub {
	case "list", "ls":
		if len(args) != 0 {
			return fail("service list takes no words")
		}
		sub = "list"
	case "add":
		p, err := parseServiceAdd(args)
		if err == nil {
			err = placeService(p, host)
		}
		if err != nil {
			return fail("%s", err)
		}
		params = p
	case "attach":
		if len(args) < 1 || len(args) > 2 || strings.HasPrefix(args[0], "--") {
			return fail("service attach needs a service name, then the terminal unless it is this one")
		}
		params["name"] = args[0]
		if len(args) == 2 {
			params["terminal"] = args[1] // a pane, process id or name: the daemon's to find
		}
	case "remove", "rm", "stop", "start", "restart":
		if len(args) != 1 || strings.HasPrefix(args[0], "--") {
			return fail("service %s needs exactly one service name", sub)
		}
		if sub == "rm" {
			sub = "remove"
		}
		params["name"] = args[0]
	default:
		return fail("service: unknown subcommand %q (bctl service --help)", sub)
	}
	return callService(c, sub, params, asJSON, out, errOut)
}

// callService makes one service request and prints its answer; the exit status is returned.
func callService(c caller, sub string, params map[string]any, asJSON bool, out, errOut io.Writer) int {
	raw, err := c.Call("service."+sub, params)
	if err != nil {
		return failSaid(errOut, "bctl: ", "%s", serviceRefusal(err))
	}
	if asJSON {
		fmt.Fprintln(out, string(raw))
		return 0
	}
	switch sub {
	case "list":
		var r struct {
			Services []serviceEntry `json:"services"`
			Problems []string       `json:"problems"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprint(out, formatServices(r.Services, r.Problems))
	case "remove":
		fmt.Fprintf(out, "removed %s\n", params["name"])
	default:
		var r struct {
			Service serviceEntry `json:"service"`
		}
		_ = json.Unmarshal(raw, &r)
		fmt.Fprint(out, formatServices([]serviceEntry{r.Service}, nil))
	}
	return 0
}

// formatServices is `service list`'s table, then each service's last error and the file's problems.
func formatServices(list []serviceEntry, problems []string) string {
	var b strings.Builder
	if len(list) == 0 {
		b.WriteString("No services on this host. Declare one with bctl service add.\n")
	} else {
		w := tabwriter.NewWriter(&b, 0, 0, 2, ' ', 0)
		fmt.Fprintln(w, "NAME\tSTATE\tRESTART\tPROCESS\tCOMMAND")
		for _, s := range list {
			state, rule := s.State, s.Restart
			if s.State == "backoff" && s.RetryAt != "" {
				state = "waiting to restart (at " + s.RetryAt + ")"
			}
			if s.SupervisedBy == "outside" {
				rule = "outside"
			}
			fmt.Fprintf(w, "%s\t%s\t%s\t%s\t%s\n", s.Name, state, rule, dash(shortID(s.ProcessID)), clip(cleanLine(s.Command), 70))
		}
		_ = w.Flush()
		for _, s := range list {
			if s.LastError != "" {
				fmt.Fprintf(&b, "%s: last error: %s\n", s.Name, cleanLine(s.LastError))
			}
		}
	}
	for _, p := range problems {
		fmt.Fprintf(&b, "problem: %s\n", cleanLine(p))
	}
	return b.String()
}

func cmdService(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, serviceUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	// --json before the command's own -- only: after it, every word is the service's.
	cut := indexOf(rest, "--")
	if cut < 0 {
		cut = len(rest)
	}
	asJSON := hasFlag(rest[:cut], "--json")
	if asJSON {
		rest = append(dropFlag(rest[:cut], "--json"), rest[cut:]...)
	}
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runService(c, args[0], rest, host, asJSON, os.Stdout, os.Stderr))
}

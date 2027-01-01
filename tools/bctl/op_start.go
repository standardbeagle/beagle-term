package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// cliSessionKey names the one session manager every `bctl op start` shares. A manager owns a
// PowerShell runspace, so a fresh key per call would leak one per command; a stable key reconnects
// to the same one.
const cliSessionKey = "bctl-cli"

// startOptions is what precedes the `--` in `bctl op start`.
type startOptions struct {
	cwd           string
	wait          bool
	timeoutSec    float64  // -1 when not given
	reportTo      string   // parent terminal to tell when this one needs input or finishes; "self" = $BEAGLE_PROCESS_ID
	endWithParent bool     // the daemon ends this one when its (proven) parent goes; parent = reportTo, else this terminal
	rerun         bool     // run it again by itself when the session server stops while it runs; without it, it stays ended
	once          bool     // never run it again by itself: the default, said out loud; wins over rerun
	longLived     bool     // --service: never ends (a watcher, a feed, a local server); booked as a tman service
	restart       string   // with --service: declare it a service with this restart rule (service.go) instead of starting an operation
	hasRestart    bool     // --restart was given, whatever its value
	secrets       []string // names the daemon resolves from this host's leases into the command's environment
	tags          []string // labels for the tag: event selector
	keep          []string // files wanted with its result, whatever way it ends
	remove        []string // what it writes outside its own temporary folder and nobody needs after it
	command       []string
	template      string // an agent template on the daemon's host; the trailing words are then its task
	task          string
	title         string // --name: the terminal's name (a template names it <prefix>-<n> otherwise)
}

// parseStartArgs splits `[--cwd D] [--wait] [--timeout S] -- cmd args...`. Everything after the first
// `--` belongs to the command, so its own flags are never read as ours. With `--template <name>` there
// is no command: the remaining words (all of them after a `--`) are the task, joined by spaces, and the
// daemon decides what that starts.
func parseStartArgs(args []string) (startOptions, error) {
	opts := startOptions{timeoutSec: -1}
	var words []string
	finish := func() (startOptions, error) {
		if opts.hasRestart {
			return opts, fmt.Errorf("op start: --restart goes with --service, --name and a command after --")
		}
		if opts.template == "" {
			if len(words) > 0 {
				return opts, fmt.Errorf("op start: unexpected %q (put the command after --)", words[0])
			}
			return opts, fmt.Errorf("op start: put the command after --, e.g. bctl op start -- make test")
		}
		opts.task = strings.Join(words, " ")
		return opts, nil
	}
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case a == "--":
			if opts.template != "" {
				words = append(words, args[i+1:]...)
				return finish()
			}
			opts.command = args[i+1:]
			if len(opts.command) == 0 {
				return opts, fmt.Errorf("op start: nothing to run after --")
			}
			return opts, opts.checkRestart()
		case a == "--template" && i+1 < len(args):
			i++
			opts.template = args[i]
		case strings.HasPrefix(a, "--template="):
			opts.template = strings.TrimPrefix(a, "--template=")
		case a == "--name" && i+1 < len(args):
			i++
			opts.title = args[i]
		case strings.HasPrefix(a, "--name="):
			opts.title = strings.TrimPrefix(a, "--name=")
		case a == "--report-to" && i+1 < len(args):
			i++
			opts.reportTo = args[i]
		case strings.HasPrefix(a, "--report-to="):
			opts.reportTo = strings.TrimPrefix(a, "--report-to=")
		case a == "--tag" && i+1 < len(args):
			i++
			opts.tags = append(opts.tags, args[i])
		case strings.HasPrefix(a, "--tag="):
			opts.tags = append(opts.tags, strings.TrimPrefix(a, "--tag="))
		case a == "--keep" && i+1 < len(args):
			i++
			opts.keep = append(opts.keep, args[i])
		case strings.HasPrefix(a, "--keep="):
			opts.keep = append(opts.keep, strings.TrimPrefix(a, "--keep="))
		case a == "--remove" && i+1 < len(args):
			i++
			opts.remove = append(opts.remove, args[i])
		case strings.HasPrefix(a, "--remove="):
			opts.remove = append(opts.remove, strings.TrimPrefix(a, "--remove="))
		case a == "--wait":
			opts.wait = true
		case a == "--end-with-parent":
			opts.endWithParent = true
		case a == "--rerun":
			opts.rerun = true
		case a == "--once":
			opts.once = true
		case a == "--service" || a == "--long-lived":
			opts.longLived = true
		case a == "--restart" && i+1 < len(args):
			i++
			opts.restart, opts.hasRestart = args[i], true
		case strings.HasPrefix(a, "--restart="):
			opts.restart, opts.hasRestart = strings.TrimPrefix(a, "--restart="), true
		case a == "--secret" && i+1 < len(args):
			i++
			opts.secrets = append(opts.secrets, args[i])
		case strings.HasPrefix(a, "--secret="):
			opts.secrets = append(opts.secrets, strings.TrimPrefix(a, "--secret="))
		case a == "--cwd" && i+1 < len(args):
			i++
			opts.cwd = args[i]
		case strings.HasPrefix(a, "--cwd="):
			opts.cwd = strings.TrimPrefix(a, "--cwd=")
		case a == "--timeout" && i+1 < len(args):
			i++
			v, err := strconv.ParseFloat(args[i], 64)
			if err != nil || v < 0 {
				return opts, fmt.Errorf("invalid --timeout %q", args[i])
			}
			opts.timeoutSec = v
		case a == "--pretty":
		case strings.HasPrefix(a, "--") && opts.template != "":
			return opts, fmt.Errorf("op start: unknown flag %q (put a task that starts with -- after --)", a)
		default:
			words = append(words, a)
		}
	}
	return finish()
}

// checkRestart refuses a restart rule beside what a declared service has no place for, rather than drop it.
func (o startOptions) checkRestart() error {
	switch {
	case !o.hasRestart:
		return nil
	case !isRestartRule(o.restart):
		return fmt.Errorf("op start: --restart is %s", strings.Join(restartRules, ", "))
	case !o.longLived || o.title == "":
		return fmt.Errorf("op start: --restart goes with --service and --name <name>")
	case o.wait || o.endWithParent || o.rerun || o.once || o.reportTo != "" || len(o.tags) > 0 || len(o.keep) > 0 || len(o.remove) > 0 || o.timeoutSec >= 0:
		return fmt.Errorf("op start: a service with a restart rule takes --name, --cwd and --secret only")
	}
	return nil
}

// serviceParams is the declaration `op start --service --restart` makes.
func (o startOptions) serviceParams() map[string]any {
	p := map[string]any{"name": o.title, "command": o.command[0], "args": append([]string{}, o.command[1:]...), "restart": o.restart}
	if o.cwd != "" {
		p["cwd"] = o.cwd
	}
	if len(o.secrets) > 0 {
		p["secrets"] = o.secrets
	}
	return p
}

// spawnSpec is one process.spawn: a command, or a template and its task, which the daemon expands.
type spawnSpec struct {
	cwd           string
	command       []string
	template      string
	task          string
	title         string
	env           map[string]string
	endWithParent bool
	rerun         bool
	once          bool
	longLived     bool
	tags          []string
	secrets       []string
	keep          []string
	remove        []string
}

// startSpawn runs spec's command in the daemon and returns its operation and process ids. cwd must already
// be absolute for the daemon's host. Shared by the CLI and the MCP server, so it never exits.
// With a template, only its name and the task are sent: the daemon of the host that runs it reads the
// template file and builds the argv.
// secrets are names the daemon resolves from its own leases (process.spawn {secrets}): the value never
// passes through this process.
// tags label the process for the tag: event selector; the daemon refuses a malformed one.
// keep and remove say what becomes of its output (docs/features/job-endings.md); the daemon refuses what it can't do, and an older one ignores both.
// endWithParent asks the daemon to end the command when its parent goes (process.spawn {endWithParent}):
// the parent is env's BEAGLE_REPORT_TO, else the terminal this runs in. The daemon decides whether the
// link counts and refuses the spawn when it does not; nothing is decided here.
func startSpawn(client caller, spec spawnSpec) (opID, processID string, err error) {
	cwd, command, env, tags, secrets := spec.cwd, spec.command, spec.env, spec.tags, spec.secrets
	if len(command) == 0 && spec.template == "" {
		return "", "", fmt.Errorf("nothing to run")
	}
	sessionManagerID, err := cliSessionManager(client)
	if err != nil {
		return "", "", err
	}

	params := map[string]any{
		"sessionManagerId": sessionManagerID,
		"cols":             120,
		"rows":             40,
		// No job-control parent: under one, a stop of the command is honoured and waits for a resume
		// that nobody sends to an operation, freezing the whole tree. Ignored by an older daemon.
		"jobControl": false,
		// A fact for the daemon's fleet decision (docs/features/fleet-allocation.md): this is a launched
		// operation, so where the host has tman it runs under `tman run` with a kind the daemon infers.
		"launch": "operation",
	}
	if spec.template != "" {
		params["template"] = spec.template
		if spec.task != "" {
			params["task"] = spec.task
		}
	} else {
		params["command"] = command[0]
		params["args"] = command[1:]
	}
	if spec.title != "" {
		params["title"] = spec.title
	}
	if cwd != "" {
		params["cwd"] = cwd
	}
	if len(env) > 0 {
		params["env"] = env
	}
	if len(secrets) > 0 {
		params["secrets"] = secrets
	}
	if len(tags) > 0 {
		params["tags"] = tags
	}
	if len(spec.keep) > 0 {
		params["keep"] = spec.keep
	}
	if len(spec.remove) > 0 {
		params["remove"] = spec.remove
	}
	if spec.endWithParent {
		params["endWithParent"] = true
	}
	// A command the session server's stop cut off stays ended unless its starter asked for a re-run. Both facts are
	// sent as given and the daemon decides: once wins over rerun, and so does its list of commands that never repeat
	// (push, publish, deploy, merge). A daemon from before this rule ignores rerun.
	if spec.rerun {
		params["rerun"] = true
	}
	if spec.once {
		params["once"] = true
	}
	// A fact for the daemon's booking decision (LaunchBooking): this never ends, so where tman runs work it is
	// booked as a service at a floor of nearly nothing instead of holding a core of the queue. An older daemon ignores it.
	if spec.longLived {
		params["longLived"] = true
	}
	spawned, err := client.Call("process.spawn", params)
	if err != nil {
		return "", "", err
	}
	var sp struct {
		ProcessID string `json:"processId"`
	}
	if err := json.Unmarshal(spawned, &sp); err != nil || sp.ProcessID == "" {
		return "", "", fmt.Errorf("the daemon did not return a process id")
	}
	return "op-" + sp.ProcessID, sp.ProcessID, nil
}

// cmdOpStart starts a command in the daemon and prints its operation. The daemon keeps it running
// after this process exits, so the work outlives the terminal it was started from.
func cmdOpStart(args []string, host string) {
	opts, err := parseStartArgs(args)
	if err != nil {
		fatal(err.Error())
	}
	pretty := hasFlag(args, "--pretty")

	if opts.hasRestart {
		if err := checkServiceHost("add", host); err != nil {
			fatal(err.Error())
		}
	}

	cwd := opts.cwd
	if cwd != "" && host == "" {
		// Resolved here because the daemon requires an absolute path and "here" means the caller's.
		// A remote --cwd is the host's path and is sent as given.
		if cwd, err = filepath.Abs(cwd); err != nil {
			fatal(err.Error())
		}
	}

	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	if opts.hasRestart {
		params := opts.serviceParams()
		if err := placeService(params); err != nil {
			fatal(err.Error())
		}
		code := callService(client, "add", params, true, os.Stdout, os.Stderr)
		client.Close()
		os.Exit(code)
	}

	opID, processID, err := startSpawn(client, spawnSpec{cwd: cwd, command: opts.command, template: opts.template,
		task: opts.task, title: opts.title, env: byAgent(reportEnv(opts.reportTo), inAgent()), endWithParent: opts.endWithParent, rerun: opts.rerun, once: opts.once, longLived: opts.longLived,
		tags: opts.tags, secrets: opts.secrets, keep: opts.keep, remove: opts.remove})
	if err != nil {
		fatal(err.Error())
	}

	if !opts.wait {
		outputJSON(json.RawMessage(fmt.Sprintf(`{"operationId":%q,"processId":%q}`, opID, processID)), pretty)
		return
	}

	waitParams := map[string]any{"operationId": opID}
	if opts.timeoutSec >= 0 {
		waitParams["timeoutMs"] = int(opts.timeoutSec * 1000)
	}
	result, err := waitOperation(client, func() (*Client, error) { return connectForOp(host) }, waitParams)
	if err != nil {
		fatal(err.Error())
	}
	printOperation("wait", result, pretty)
	os.Exit(opExitStatus("wait", result))
}

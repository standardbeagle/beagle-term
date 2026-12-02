package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
)

// cliSessionKey names the one session manager every `beaglectl op start` shares. A manager owns a
// PowerShell runspace, so a fresh key per call would leak one per command; a stable key reconnects
// to the same one.
const cliSessionKey = "beaglectl-cli"

// startOptions is what precedes the `--` in `beaglectl op start`.
type startOptions struct {
	cwd           string
	wait          bool
	timeoutSec    float64  // -1 when not given
	reportTo      string   // parent terminal to tell when this one needs input or finishes; "self" = $BEAGLE_PROCESS_ID
	endWithParent bool     // the daemon ends this one when its (proven) parent goes; parent = reportTo, else this terminal
	secrets       []string // names the daemon resolves from this host's leases into the command's environment
	tags          []string // labels for the tag: event selector
	command       []string
}

// parseStartArgs splits `[--cwd D] [--wait] [--timeout S] -- cmd args...`. Everything after the first
// `--` belongs to the command, so its own flags are never read as ours.
func parseStartArgs(args []string) (startOptions, error) {
	opts := startOptions{timeoutSec: -1}
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case a == "--":
			opts.command = args[i+1:]
			if len(opts.command) == 0 {
				return opts, fmt.Errorf("op start: nothing to run after --")
			}
			return opts, nil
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
		case a == "--wait":
			opts.wait = true
		case a == "--end-with-parent":
			opts.endWithParent = true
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
		default:
			return opts, fmt.Errorf("op start: unexpected %q (put the command after --)", a)
		}
	}
	return opts, fmt.Errorf("op start: put the command after --, e.g. beaglectl op start -- make test")
}

// startOperation runs command in the daemon and returns its operation and process ids. cwd must already
// be absolute for the daemon's host. Shared by the CLI and the MCP server, so it never exits.
// secrets are names the daemon resolves from its own leases (process.spawn {secrets}): the value never
// passes through this process.
// tags label the process for the tag: event selector; the daemon refuses a malformed one.
// endWithParent asks the daemon to end the command when its parent goes (process.spawn {endWithParent}):
// the parent is env's BEAGLE_REPORT_TO, else the terminal this runs in. The daemon decides whether the
// link counts and refuses the spawn when it does not; nothing is decided here.
func startOperation(client *Client, cwd string, command []string, env map[string]string, endWithParent bool, tags []string, secrets ...string) (opID, processID string, err error) {
	if len(command) == 0 {
		return "", "", fmt.Errorf("nothing to run")
	}
	conn, err := client.Call("sm.connect", map[string]any{"connectionKind": "local", "sessionKey": cliSessionKey})
	if err != nil {
		return "", "", err
	}
	var connected struct {
		SessionManagerID string `json:"sessionManagerId"`
	}
	if err := json.Unmarshal(conn, &connected); err != nil || connected.SessionManagerID == "" {
		return "", "", fmt.Errorf("the daemon did not return a session manager")
	}

	params := map[string]any{
		"sessionManagerId": connected.SessionManagerID,
		"command":          command[0],
		"args":             command[1:],
		"cols":             120,
		"rows":             40,
		// No job-control parent: under one, a stop of the command is honoured and waits for a resume
		// that nobody sends to an operation, freezing the whole tree. Ignored by an older daemon.
		"jobControl": false,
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
	if endWithParent {
		params["endWithParent"] = true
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

	opID, processID, err := startOperation(client, cwd, opts.command, reportEnv(opts.reportTo), opts.endWithParent, opts.tags, opts.secrets...)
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
	result, err := client.Call("operation.wait", waitParams)
	if err != nil {
		fatal(err.Error())
	}
	outputJSON(json.RawMessage(result), pretty)
	os.Exit(opExitStatus("wait", result))
}

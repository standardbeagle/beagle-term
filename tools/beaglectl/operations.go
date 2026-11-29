package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// Exit statuses for `beaglectl op wait`/`cancel`, chosen so a script can branch on them without parsing JSON.
const (
	exitTimedOut  = 124 // still running when --timeout passed (the same code timeout(1) uses)
	exitCancelled = 130 // ended because it was cancelled
	exitNotFound  = 125 // the daemon has no such operation: reaped, or the daemon restarted
)

type operation struct {
	OperationID string  `json:"operationId"`
	State       string  `json:"state"`
	Done        bool    `json:"done"`
	ExitCode    *int    `json:"exitCode"`
	Tail        *string `json:"tail"`
}

// cmdOp implements `beaglectl op list|get|wait|cancel`. These talk to the session-server daemon, not the
// GUI, so they work with the window closed and for work another client started.
func cmdOp(args []string) {
	if len(args) == 0 {
		fatal("op requires a subcommand\nUsage: beaglectl op start|list|get|wait|cancel [<operation-id>] [--timeout <seconds>] [--force <clientId>]")
	}
	sub, rest := args[0], args[1:]
	host, rest := takeHostFlag(rest)
	if sub == "start" {
		cmdOpStart(rest, host)
		return
	}
	remaining, pretty, _ := parseFlagsAndArgs(rest)
	timeoutSec, force, remaining := takeOpFlags(remaining)

	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	switch sub {
	case "list":
		result, err := client.Call("operation.list", map[string]any{"runningOnly": hasFlag(rest, "--running")})
		if err != nil {
			fatal(err.Error())
		}
		outputJSON(json.RawMessage(result), pretty)

	case "get", "wait", "cancel":
		if len(remaining) == 0 {
			fatal(fmt.Sprintf("op %s requires an operation id", sub))
		}
		params := map[string]any{"operationId": remaining[0]}
		method := "operation." + sub
		if sub == "wait" && timeoutSec >= 0 {
			params["timeoutMs"] = int(timeoutSec * 1000)
		}
		if sub == "cancel" && force != "" {
			params["force"] = force
		}

		result, err := client.Call(method, params)
		if err != nil {
			var rpcErr *RPCError
			if errors.As(err, &rpcErr) && rpcErr.Reason() == "not-found" {
				fmt.Fprintf(os.Stderr, "beaglectl: %s\n", rpcErr.Message)
				os.Exit(exitNotFound)
			}
			if heldByUser(err) {
				fatal(userHeldText(err, force))
			}
			if holder := holderOf(err); holder != "" {
				// The daemon refuses to let one client stop work another is attached to, unless the
				// caller names that holder. Say who it is so the override is a decision, not a guess.
				fmt.Fprintf(os.Stderr, "beaglectl: %v\nbeaglectl: held by client %s; to stop it anyway: beaglectl op %s %s --force %s\n",
					err, holder, sub, remaining[0], holder)
				os.Exit(1)
			}
			fatal(err.Error())
		}
		outputJSON(json.RawMessage(result), pretty)
		os.Exit(opExitStatus(sub, result))

	default:
		fatal(fmt.Sprintf("unknown op subcommand %q", sub))
	}
}

// opExitStatus maps an operation's state to a process exit status. `get` and `cancel` report success
// when the call worked; only `wait` mirrors the outcome, since waiting is how a script gates on it.
func opExitStatus(sub string, result json.RawMessage) int {
	if sub != "wait" {
		return 0
	}
	var op operation
	if err := json.Unmarshal(result, &op); err != nil {
		return 1
	}
	switch {
	case !op.Done:
		return exitTimedOut
	case op.State == "cancelled":
		return exitCancelled
	case op.ExitCode == nil:
		return 1
	case *op.ExitCode >= 0 && *op.ExitCode <= 255:
		return *op.ExitCode
	default:
		return 1
	}
}

// takeOpFlags pulls --timeout <seconds> and --force <clientId> out of args. timeoutSec is -1 when absent.
func takeOpFlags(args []string) (timeoutSec float64, force string, remaining []string) {
	timeoutSec = -1
	for i := 0; i < len(args); i++ {
		switch {
		case args[i] == "--timeout" && i+1 < len(args):
			i++
			if v, err := strconv.ParseFloat(args[i], 64); err == nil && v >= 0 {
				timeoutSec = v
			} else {
				fatal(fmt.Sprintf("invalid --timeout %q", args[i]))
			}
		case strings.HasPrefix(args[i], "--timeout="):
			v, err := strconv.ParseFloat(strings.TrimPrefix(args[i], "--timeout="), 64)
			if err != nil || v < 0 {
				fatal(fmt.Sprintf("invalid %s", args[i]))
			}
			timeoutSec = v
		case args[i] == "--force" && i+1 < len(args):
			i++
			force = args[i]
		case args[i] == "--running":
			// handled by the caller via hasFlag
		default:
			remaining = append(remaining, args[i])
		}
	}
	return
}

func hasFlag(args []string, flag string) bool {
	for _, a := range args {
		if a == flag {
			return true
		}
	}
	return false
}

// heldByUser reports a refusal for something the user's WINDOW holds. The daemon names no holder
// then (heldBy "user"): a window is overridden only by the user's own Allow in the window, which
// `force user` asks for. Printing the window's id was a paste-ready way past the user.
func heldByUser(err error) bool {
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		return false
	}
	var d struct {
		HeldBy string `json:"heldBy"`
	}
	_ = json.Unmarshal(rpcErr.Data, &d)
	return d.HeldBy == "user"
}

// userHeldText words a refusal for a user-held terminal: what happened, and that only the user can
// allow it. Never a command to paste: --force user only ASKS, and the user answers in the window.
func userHeldText(err error, force string) string {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		switch rpcErr.Reason() {
		case "user-declined":
			return fmt.Sprintf("%v. The user said no in the window; do not ask again unless they tell you to.", err)
		case "user-no-answer":
			return fmt.Sprintf("%v. Nobody answered in the window; ask the user before trying again.", err)
		}
	}
	if force != "" {
		return err.Error()
	}
	return fmt.Sprintf("%v. The user's window holds this terminal. Ask the user first; if they agree, "+
		"repeating it with force \"user\" shows them an Allow/Deny question in the window.", err)
}

// holderOf returns data.holderClientId from a refusal, or "".
func holderOf(err error) string {
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		return ""
	}
	var d struct {
		HolderClientID string `json:"holderClientId"`
	}
	_ = json.Unmarshal(rpcErr.Data, &d)
	return d.HolderClientID
}

// takeHostFlag removes --host <uri> / --host=<uri> from args. BEAGLE_HOST supplies a default.
func takeHostFlag(args []string) (host string, rest []string) {
	host = os.Getenv("BEAGLE_HOST")
	for i := 0; i < len(args); i++ {
		switch {
		case args[i] == "--host" && i+1 < len(args):
			i++
			host = args[i]
		case strings.HasPrefix(args[i], "--host="):
			host = strings.TrimPrefix(args[i], "--host=")
		default:
			rest = append(rest, args[i])
		}
		// Everything after -- belongs to a command being started, never to us.
		if args[i] == "--" {
			rest = append(rest, args[i+1:]...)
			break
		}
	}
	return
}

// connectForOp opens the local daemon, or a remote host's when --host / BEAGLE_HOST named one.
func connectForOp(host string) (*Client, error) {
	if host == "" {
		return ConnectDaemon()
	}
	return ConnectHost(host)
}

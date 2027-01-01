package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// Exit statuses for `bctl op wait`/`cancel`, chosen so a script can branch on them without parsing JSON.
const (
	exitTimedOut  = 124 // still running when --timeout passed (the same code timeout(1) uses)
	exitCancelled = 130 // ended because it was cancelled
	exitNotFound  = 125 // the daemon has no such operation: reaped, or the daemon restarted
	// The session server stopped while it ran and it was not run again. No verdict on the command, so neither its exit
	// code nor a retry code (75).
	exitCutOff = 122
)

// stateCutOff is the end state of an operation the session server's stop cut off and nothing ran again. A server from
// before it never sends it.
const stateCutOff = "cut-off"

type operation struct {
	OperationID string  `json:"operationId"`
	State       string  `json:"state"`
	Done        bool    `json:"done"`
	ExitCode    *int    `json:"exitCode"`
	Tail        *string `json:"tail"`
	Note        string  `json:"note"` // the daemon's own words, e.g. how to start a cut-off operation again
	Outcome     *struct {
		// The daemon's sentence for why nobody knows how it ended.
		Reason string `json:"reason"`
	} `json:"outcome"`
}

func init() {
	declareTargets("op", map[string]int{"get": 1, "wait": 1, "cancel": 1, "repaired": 1}, "--report-to")
}

// cmdOp implements `bctl op list|get|wait|cancel|repaired`. These talk to the session-server daemon, not the
// GUI, so they work with the window closed and for work another client started.
func cmdOp(args []string) {
	if len(args) == 0 {
		fatal("op requires a subcommand\nUsage: bctl op start|list|get|wait|cancel|repaired [<operation-id>] [--timeout <seconds>] [--force <clientId>]")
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
		result, err := client.Call("operation.list", map[string]any{"runningOnly": hasFlag(rest, "--running"), "unrepaired": hasFlag(rest, "--unrepaired")})
		if err != nil {
			fatal(err.Error())
		}
		if hasFlag(rest, "--unrepaired") && !listsUnrepaired(result) {
			fatal("this session server is too old to tell which operations wait for a repair; bctl op list shows them all")
		}
		outputJSON(json.RawMessage(result), pretty)

	case "get", "wait", "cancel", "repaired":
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

		var result json.RawMessage
		if sub == "wait" {
			// A server replace mid-wait: follow it to the next daemon, which answers for this id (op_wait.go).
			result, err = waitOperation(client, func() (*Client, error) { return connectForOp(host) }, params)
		} else {
			result, err = client.Call(method, params)
		}
		if err != nil {
			refusedOrFatal(err, "op "+sub+" "+remaining[0], force)
		}
		printOperation(sub, result, pretty)
		os.Exit(opExitStatus(sub, result))

	default:
		fatal(fmt.Sprintf("unknown op subcommand %q", sub))
	}
}

// printOperation prints an operation as the daemon gave it and, on stderr, says in plain words when it was cut off or
// why a wait has no exit code: a script reads the JSON, and a person at the terminal must not take that for a failure.
func printOperation(sub string, result json.RawMessage, pretty bool) {
	outputJSON(result, pretty)
	if text := cutOffText(result); text != "" {
		fmt.Fprintln(os.Stderr, "bctl: "+text)
	} else if why := opUnknownReason(sub, result); why != "" {
		fmt.Fprintln(os.Stderr, "bctl: "+why)
	}
}

// cutOffText says what happened to a cut-off operation and how to start it again, or "" for any other state.
func cutOffText(result json.RawMessage) string {
	var op operation
	if json.Unmarshal(result, &op) != nil || op.State != stateCutOff {
		return ""
	}
	what := "this operation"
	if op.OperationID != "" {
		what = stripControl(op.OperationID)
	}
	note := strings.TrimSpace(stripControl(op.Note))
	if note == "" {
		note = "Start it again with bctl op start if you still need it."
	}
	return "The session server stopped while " + what + " ran. It was NOT run again, and its result is not known. " + note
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
	case op.State == stateCutOff:
		return exitCutOff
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

// opUnknownReason is why a waited-for operation has no exit code: said beside the 1 that `wait` then ends with, which
// alone reads as a failed run.
func opUnknownReason(sub string, result json.RawMessage) string {
	var op operation
	if sub != "wait" || json.Unmarshal(result, &op) != nil || !op.Done || op.ExitCode != nil || op.Outcome == nil {
		return ""
	}
	return op.Outcome.Reason
}

// takeOpFlags pulls --timeout <seconds> and --force <clientId> out of args. timeoutSec is -1 when absent.
// takeOpFlags removes --timeout and --force. A flag missing its value is an error: it used to fall
// through into remaining, so `op wait --timeout` sent "--timeout" as the operation id and reported a
// misleading not-found (exit 125).
func takeOpFlags(args []string) (timeoutSec float64, force string, remaining []string) {
	timeoutSec, force, remaining, err := parseOpFlags(args)
	if err != nil {
		fatal(err.Error())
	}
	return timeoutSec, force, remaining
}

func parseOpFlags(args []string) (timeoutSec float64, force string, remaining []string, err error) {
	timeoutSec = -1
	for i := 0; i < len(args); i++ {
		switch {
		case args[i] == "--timeout" || args[i] == "--force":
			if i+1 >= len(args) {
				return 0, "", nil, fmt.Errorf("%s needs a value", args[i])
			}
			i++
			if args[i-1] == "--force" {
				force = args[i]
				continue
			}
			v, perr := strconv.ParseFloat(args[i], 64)
			if perr != nil || v < 0 {
				return 0, "", nil, fmt.Errorf("invalid --timeout %q", args[i])
			}
			timeoutSec = v
		case strings.HasPrefix(args[i], "--timeout="):
			v, perr := strconv.ParseFloat(strings.TrimPrefix(args[i], "--timeout="), 64)
			if perr != nil || v < 0 {
				return 0, "", nil, fmt.Errorf("invalid %s", args[i])
			}
			timeoutSec = v
		case args[i] == "--running" || args[i] == "--unrepaired":
			// handled by the caller via hasFlag
		default:
			remaining = append(remaining, args[i])
		}
	}
	return timeoutSec, force, remaining, nil
}

// listsUnrepaired reports whether the server answered what was asked: an older one ignores it and lists every operation.
func listsUnrepaired(result json.RawMessage) bool {
	var said struct {
		Unrepaired bool `json:"unrepaired"`
	}
	return json.Unmarshal(result, &said) == nil && said.Unrepaired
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
			return errText(err) + ". The user said no in the window; do not ask again unless they tell you to."
		case "user-no-answer":
			return errText(err) + ". Nobody answered in the window; ask the user before trying again."
		case "user-not-asked":
			return errText(err) + ". Too many questions are open already; try again later."
		case "user-no-window":
			return errText(err) + ". Nobody was asked; try again when the user has BeagleTerm open."
		}
	}
	if force != "" {
		return errText(err)
	}
	return errText(err) + ". The user's window holds this terminal. Ask the user first; if they agree, " +
		"repeating it with force \"user\" shows them an Allow/Deny question in the window."
}

// refusalText words a daemon error for the caller and picks the exit status: the one formatter behind
// the CLI (refusedOrFatal: term, op) and the MCP tools (describeErr). overrideHint renders the
// override in the caller's own terms (a command line, or an MCP argument); it is offered only for an
// agent's hold and only when no force was given - a refusal that names a holder after a force means
// the hold changed hands, and repeating the hint would invite forcing past someone new unread.
func refusalText(err error, force string, overrideHint func(holder string) string) (string, int) {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) && rpcErr.Reason() == "not-found" {
		return rpcErr.Message, exitNotFound
	}
	if heldByUser(err) {
		return userHeldText(err, force), 1
	}
	if holder := holderOf(err); holder != "" && force == "" {
		return fmt.Sprintf("%s. Held by client %s, another agent's work: tell the user before overriding; to do it anyway: %s",
			errText(err), holder, overrideHint(holder)), 1
	}
	return errText(err), exitStatusFor(errText(err))
}

// errText is a daemon error's own message, without the transport's "rpc error N:" prefix.
func errText(err error) string {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		return rpcErr.Message
	}
	return err.Error()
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

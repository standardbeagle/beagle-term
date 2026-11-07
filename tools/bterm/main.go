// bterm is a CLI tool for interacting with a running BeagleTerm instance
// via its Unix domain socket control interface.
package main

import (
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

var version = "0.1.0"

func main() {
	if len(os.Args) < 2 {
		printUsage()
		os.Exit(1)
	}

	cmd := os.Args[1]
	args := os.Args[2:]

	switch cmd {
	case "exec":
		cmdExec(args)
	case "var":
		cmdVar(args)
	case "list":
		cmdList(args)
	case "status":
		cmdStatus(args)
	case "widget":
		cmdWidget(args)
	case "send":
		cmdSend(args)
	case "wait":
		// The GUI control socket never had exec.wait. Waiting is an operation on the daemon now.
		fatal("wait was replaced by: bterm op wait <operation-id> (see bterm help)")
	case "hooks":
		cmdHooks(args)
	case "activity":
		cmdActivity(args)
	case "op":
		cmdOp(args)
	case "version":
		fmt.Println(version)
	case "help", "--help", "-h":
		printUsage()
	default:
		fmt.Fprintf(os.Stderr, "bterm: unknown command %q\n", cmd)
		printUsage()
		os.Exit(1)
	}
}

func printUsage() {
	fmt.Fprintf(os.Stderr, `bterm — BeagleTerm CLI tool v%s

Usage:
  bterm exec <command>          Execute a PowerShell command, get JSON output
  bterm var <name>              Read a PowerShell variable value
  bterm list [sessions|bg|jobs] List active resources
  bterm status                  Terminal status (cwd, git, running state)
  bterm widget <id>             Get widget data by ID
  bterm send <type> <json>      Send an arbitrary message
  bterm op start [--host <uri>] [--cwd <dir>] [--wait [--timeout <s>]] -- <cmd> [args]   Run a command in the session server;
                                it keeps running after this process exits ("--wait" mirrors its exit code)
  (every "op" command takes --host wsl://[Distro] | ssh://[user@]host[:port], or BEAGLE_HOST)
  bterm activity list [--needs-input]   Every live process and what it is doing (waiting on you / working / idle)
  bterm activity report --state <s>     From an agent hook: say what this terminal is doing (uses BEAGLE_PROCESS_ID)
  bterm hooks print <claude|codex|gemini>  Print the hook config that makes that AI CLI report to BeagleTerm
  bterm op list [--running]     List operations the session server knows (works with the GUI closed)
  bterm op get <id>             Read one operation: state, exit code, output tail
  bterm op wait <id> [--timeout <s>]   Block until it ends; exit status is its exit code
                                (124 still running, 125 unknown, 130 cancelled)
  bterm op cancel <id> [--force <clientId>]   Stop it; naming the holder to override one
  bterm version                 Print version
  bterm help                    Show this help

Flags:
  --pretty    Pretty-print JSON output
  --session   Specify session ID

Environment:
  BEAGLE_CONTROL_SOCKET  Unix socket path (auto-discovered)
  BEAGLE_CONTROL_KEY     Authentication key (auto-discovered)
  BEAGLE_DAEMON_SOCKET   Session-server socket for "bterm op" (auto-discovered)
  BEAGLE_DAEMON_KEY      Its key, when the daemon wants one
  BEAGLETERM_INSTANCE    Which instance's daemon to find (default: the installed app's)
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
		fmt.Fprintf(os.Stderr, "bterm: json encode error: %v\n", err)
		os.Exit(1)
	}
	fmt.Println(string(data))
}

func fatal(msg string) {
	fmt.Fprintf(os.Stderr, "bterm: %s\n", msg)
	os.Exit(1)
}

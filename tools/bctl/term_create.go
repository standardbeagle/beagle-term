package main

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
)

// feedChunkBytes is the most one process.feed carries (the daemon's FeedConnection.MaxChunkBytes).
const feedChunkBytes = 32 * 1024

// createOptions is `bctl term create`'s flags.
type createOptions struct {
	readonly   bool
	fromStdin  bool
	closeOnEOF bool
	title      string
	desktop    string
	cols, rows int
}

// parseCreateArgs reads `term create --readonly [--title T] [--desktop D] [--cols N] [--rows N]
// [--close-on-eof] --from-stdin`. A read-only terminal fed from stdin is the only kind there is: a
// terminal that runs something is `op start`, and one with no feed would end the moment this exits.
func parseCreateArgs(args []string) (createOptions, error) {
	var o createOptions
	for i := 0; i < len(args); i++ {
		a := args[i]
		value := func(name string) (string, error) {
			if v, ok := strings.CutPrefix(a, name+"="); ok {
				return v, nil
			}
			if i+1 >= len(args) {
				return "", fmt.Errorf("term create: %s needs a value", name)
			}
			i++
			return args[i], nil
		}
		number := func(name string) (int, error) {
			v, err := value(name)
			if err != nil {
				return 0, err
			}
			n, err := strconv.Atoi(v)
			if err != nil || n <= 0 {
				return 0, fmt.Errorf("term create: %s must be a positive number", name)
			}
			return n, nil
		}
		var err error
		switch {
		case a == "--readonly":
			o.readonly = true
		case a == "--from-stdin":
			o.fromStdin = true
		case a == "--close-on-eof":
			o.closeOnEOF = true
		case a == "--keep":
			o.closeOnEOF = false
		case a == "--title" || strings.HasPrefix(a, "--title="):
			o.title, err = value("--title")
		case a == "--desktop" || strings.HasPrefix(a, "--desktop="):
			o.desktop, err = value("--desktop")
		case a == "--cols" || strings.HasPrefix(a, "--cols="):
			o.cols, err = number("--cols")
		case a == "--rows" || strings.HasPrefix(a, "--rows="):
			o.rows, err = number("--rows")
		default:
			err = fmt.Errorf("term create: unexpected %q", a)
		}
		if err != nil {
			return o, err
		}
	}
	if !o.readonly {
		return o, errors.New("term create makes read-only terminals only: add --readonly (to run a command, use bctl op start)")
	}
	if !o.fromStdin {
		return o, errors.New("term create --readonly needs --from-stdin: the terminal shows what is piped in, and its feed ends when this command does")
	}
	return o, nil
}

// createParams is the process.createReadonly request for o in session manager sm.
func createParams(o createOptions, sm string) map[string]any {
	p := map[string]any{"sessionManagerId": sm, "onEnd": "keep"}
	if o.closeOnEOF {
		p["onEnd"] = "close"
	}
	if o.title != "" {
		p["title"] = o.title
	}
	if o.desktop != "" {
		p["desktop"] = o.desktop
	}
	if o.cols > 0 {
		p["cols"] = o.cols
	}
	if o.rows > 0 {
		p["rows"] = o.rows
	}
	return p
}

// cliSessionTries bounds how often cliSessionManager asks again: each time another command took the session first.
const cliSessionTries = 8

// cliSessionManager connects (or reconnects) the session manager every bctl-started terminal shares.
//
// It is shared, so a command that has it and stays connected (`op start --wait`, for as long as its command runs) must
// not keep the others out: the daemon refuses a second client by default and names the holder, and the holder is named
// back. The one it is taken from loses nothing, since starting in the session and waiting for an operation ask for no
// ownership. A session the user's window holds comes without a holder's id, and is left alone.
func cliSessionManager(c caller) (string, error) {
	params := map[string]any{"connectionKind": "local", "sessionKey": cliSessionKey}
	conn, err := c.Call("sm.connect", params)
	for try := 1; err != nil && try < cliSessionTries; try++ {
		holder := holderOf(err)
		if holder == "" {
			break
		}
		params["force"] = holder
		conn, err = c.Call("sm.connect", params)
	}
	if err != nil {
		return "", err
	}
	var connected struct {
		SessionManagerID string `json:"sessionManagerId"`
	}
	if err := json.Unmarshal(conn, &connected); err != nil || connected.SessionManagerID == "" {
		return "", fmt.Errorf("the daemon did not return a session manager")
	}
	return connected.SessionManagerID, nil
}

// errFeedEnded: the terminal stopped taking bytes (it was closed, or its feed ended another way).
var errFeedEnded = errors.New("the read-only terminal's feed has ended (it was closed)")

// feedStream sends r to read-only terminal id, one chunk per process.feed, each after the last was taken —
// the daemon answers late while the terminal is behind, which is the throttle — and then the end.
func feedStream(c caller, id string, r io.Reader) (int64, error) {
	buf := make([]byte, feedChunkBytes)
	var sent int64
	for {
		n, readErr := r.Read(buf)
		if n > 0 {
			if _, err := c.Call("process.feed", map[string]any{
				"processId": id, "data": base64.StdEncoding.EncodeToString(buf[:n]),
			}); err != nil {
				var rpc *RPCError
				if errors.As(err, &rpc) && rpc.Reason() == "ended" {
					return sent, errFeedEnded
				}
				return sent, err
			}
			sent += int64(n)
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			return sent, readErr
		}
	}
	if _, err := c.Call("process.feed", map[string]any{"processId": id, "eof": true}); err != nil {
		var rpc *RPCError
		if errors.As(err, &rpc) && rpc.Reason() == "ended" {
			return sent, nil
		}
		return sent, err
	}
	return sent, nil
}

// cmdTermCreate implements `bctl term create --readonly … --from-stdin`: prints the new terminal's id
// (one JSON line) and streams stdin into it until EOF. The terminal outlives this command with its final
// screen (or exits with --close-on-eof); `term kill <id>` or closing its tile removes it.
func cmdTermCreate(host string, args []string, pretty bool) {
	opts, err := parseCreateArgs(args)
	if err != nil {
		fatal(err.Error())
	}
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	sm, err := cliSessionManager(client)
	if err != nil {
		fatal(err.Error())
	}
	created, err := client.Call("process.createReadonly", createParams(opts, sm))
	if err != nil {
		fatal(err.Error())
	}
	var c struct {
		ProcessID string `json:"processId"`
	}
	if err := json.Unmarshal(created, &c); err != nil || c.ProcessID == "" {
		fatal("the daemon did not return a process id")
	}
	outputJSON(json.RawMessage(created), pretty)
	if _, err := feedStream(client, c.ProcessID, os.Stdin); err != nil {
		fmt.Fprintf(os.Stderr, "bctl: %v\n", err)
		os.Exit(1)
	}
}

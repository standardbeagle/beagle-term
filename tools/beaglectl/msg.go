package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"sort"
	"strconv"
	"strings"
	"text/tabwriter"
)

// `beaglectl msg` — the processes of one session-server daemon listing and messaging each other
// (docs/features/process-messaging.md). The daemon holds the mailboxes; this is a thin client over
// msg.directory / msg.send / msg.recv / msg.ack and the wait-for channels.
//
// Identity is the daemon's: it knows which terminal is calling from the BEAGLE_PROCESS_TOKEN beaglectl
// sends (client.go; CallerIdentity in the daemon). --from / --as are passed through as a claim the
// daemon checks against that token - it refuses one naming another terminal, and acts as nobody for a
// caller with no token - and beaglectl decides nothing about who it is.

const msgUsage = `Usage:
  beaglectl msg list [--json]                       Every process you can message: address, window, state, unread
  beaglectl msg send <to> <text…> [options]         Send a message (text "-" reads stdin)
      <to>: %N (pane) | @N (every pane in that window but you) | * (everyone but you) | processId | name
      --typed       type it into the target's terminal instead of its mailbox (agent TUIs; refused unless
                    the target is idle or waiting on input)
      --interrupt   type it even while the target is busy      --no-enter   type without pressing Enter
      --thread <t>  thread id                                   --json       the daemon's reply
      --no-ping     mailbox only: do not have the daemon type "you have mail" into the recipient when it
                    is an idle agent (it is told by default; see the beagleterm-messaging skill)
      --force <clientId>   typed only: type into a terminal another agent's client holds (the refusal
                    names it; your own team's panes need no force)
  beaglectl msg reply <messageId> <text…> [--typed] To the sender of that message, in its thread
  beaglectl msg recv [--wait <s>] [--max <n>] [--peek] [--json]   Read (and remove) your messages
  beaglectl msg peek [--max <n>] [--json]           Read without removing; then msg ack
  beaglectl msg ack <messageId…> | --all            Remove messages you have handled
  beaglectl msg wait [--timeout <s>]                Block until your mailbox has a message (0; 124 timed out)
  beaglectl msg channel signal|wait|lock|unlock <name> [--timeout <s>]   tmux wait-for channels
  You are the terminal you run in: the daemon knows it from BEAGLE_PROCESS_TOKEN and refuses a
  --from/--as naming another terminal. All take --host like "op" (on another host you are nobody).`

// caller is a daemon connection (*Client, or a fake in tests).
type caller interface {
	Call(method string, params any) (json.RawMessage, error)
}

type msgSender struct {
	Address   string  `json:"address"`
	ProcessID *string `json:"processId"`
	PaneID    *string `json:"paneId"`
	Name      *string `json:"name"`
}

type msgDelivery struct {
	Address        string `json:"address"`
	ProcessID      string `json:"processId"`
	Delivered      bool   `json:"delivered"`
	Mode           string `json:"mode"`
	Reason         string `json:"reason,omitempty"`
	State          string `json:"state,omitempty"`
	HolderClientID string `json:"holderClientId,omitempty"`
	// The daemon held a typed send while the user had an unfinished line in that terminal.
	WaitedForDraftMs int64 `json:"waitedForDraftMs,omitempty"`
	// The draft window ran out with the line still unfinished: it was typed in anyway.
	DraftExpired bool `json:"draftExpired,omitempty"`
}

type msgSendReply struct {
	MessageID string        `json:"messageId"`
	Thread    string        `json:"thread"`
	From      msgSender     `json:"from"`
	Results   []msgDelivery `json:"results"`
}

type msgMessage struct {
	MessageID   string    `json:"messageId"`
	Thread      string    `json:"thread"`
	ReplyTo     *string   `json:"replyTo"`
	Mode        string    `json:"mode"`
	From        msgSender `json:"from"`
	To          string    `json:"to"`
	ToProcessID string    `json:"toProcessId"`
	Text        string    `json:"text"`
	SentAt      string    `json:"sentAt"`
}

type msgRecvReply struct {
	Address   string       `json:"address"`
	Messages  []msgMessage `json:"messages"`
	Remaining int          `json:"remaining"`
}

type msgDirRow struct {
	ProcessID string  `json:"processId"`
	You       bool    `json:"you"`
	Address   string  `json:"address"`
	PaneID    *string `json:"paneId"`
	WindowID  *string `json:"windowId"`
	Kind      string  `json:"kind"`
	Command   string  `json:"command"`
	Name      string  `json:"name"`
	Title     *string `json:"title"`
	Cwd       *string `json:"cwd"`
	Pid       *int    `json:"pid"`
	State     string  `json:"state"`
	Evidence  *string `json:"evidence"`
	Attached  bool    `json:"attached"`
	Desktop   *struct {
		ID   string `json:"id"`
		Name string `json:"name"`
	} `json:"desktop"`
	Accepts struct {
		Mailbox bool `json:"mailbox"`
		Typed   bool `json:"typed"`
	} `json:"accepts"`
	Unread int `json:"unread"`
}

type msgDirectory struct {
	Processes []msgDirRow `json:"processes"`
}

func (r *msgDirRow) label() string {
	if r.Title != nil && *r.Title != "" {
		return *r.Title
	}
	return r.Name
}

// sendMessage sends and decodes the daemon's per-recipient answer. It used to retry every typed
// delivery an agent's client held, naming the holder the refusal printed - forcing past a stranger's
// hold as readily as a teammate's, with nobody deciding to. The daemon lets the sender's own team in
// (same tmux session, report-to link: msg.send's typed rule, as process.input's), and anything else
// stays refused until a caller names the holder on purpose (--force, MCP force).
func sendMessage(c caller, params map[string]any) (*msgSendReply, error) {
	raw, err := c.Call("msg.send", params)
	if err != nil {
		return nil, err
	}
	var reply msgSendReply
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	return &reply, nil
}

// msgRefusalText words a whole-request refusal from the daemon, with the candidates of an ambiguous name.
func msgRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	var d struct {
		Candidates []string `json:"candidates"`
	}
	_ = json.Unmarshal(rpc.Data, &d)
	if len(d.Candidates) > 0 {
		return fmt.Sprintf("%s: %s", rpc.Message, strings.Join(d.Candidates, ", "))
	}
	return rpc.Message
}

// ---- human output -------------------------------------------------------------------------------

func printDirectory(w io.Writer, dir msgDirectory) {
	tw := tabwriter.NewWriter(w, 0, 2, 2, ' ', 0)
	fmt.Fprintln(tw, "ADDRESS\tWINDOW\tKIND\tSTATE\tTYPED\tUNREAD\tNAME\tDESKTOP")
	for _, r := range dir.Processes {
		addr := r.Address
		if r.You {
			addr += " (you)"
		}
		win, desk := "-", "-"
		if r.WindowID != nil {
			win = *r.WindowID
		}
		if r.Desktop != nil {
			desk = r.Desktop.Name
		}
		typed := "no"
		if r.Accepts.Typed {
			typed = "yes"
		}
		fmt.Fprintf(tw, "%s\t%s\t%s\t%s\t%s\t%d\t%s\t%s\n", addr, win, r.Kind, r.State, typed, r.Unread, r.label(), desk)
	}
	tw.Flush()
}

func senderLabel(s msgSender) string {
	who := s.Address
	if s.Name != nil && *s.Name != "" && *s.Name != who {
		who += " (" + *s.Name + ")"
	}
	return who
}

func printMessages(w io.Writer, msgs []msgMessage) {
	for _, m := range msgs {
		extra := ""
		if m.Thread != "" && m.Thread != m.MessageID {
			extra += " thread " + m.Thread
		}
		if m.ReplyTo != nil && *m.ReplyTo != "" {
			extra += " re " + *m.ReplyTo
		}
		fmt.Fprintf(w, "%s from %s%s:\n", m.MessageID, senderLabel(m.From), extra)
		for _, line := range strings.Split(m.Text, "\n") {
			fmt.Fprintf(w, "  %s\n", line)
		}
	}
}

// printDeliveries reports each recipient; false when any was refused.
func printDeliveries(out, errOut io.Writer, r *msgSendReply) bool {
	ok := true
	for _, d := range r.Results {
		if d.Delivered {
			fmt.Fprintf(out, "%s -> %s (%s)%s\n", r.MessageID, d.Address, d.Mode, draftNote(d))
			continue
		}
		ok = false
		detail := d.Reason
		switch d.Reason {
		case "busy":
			detail = "busy (" + d.State + "); use --interrupt to type anyway, or send it to the mailbox"
		case "no-terminal":
			detail = "has no terminal to type into; send it to the mailbox"
		case "held":
			detail = "held by client " + d.HolderClientID + "; to type into it anyway: --force " + d.HolderClientID
		case "user-held":
			detail = "the user's window holds it; ask the user (force \"user\" asks them in the window)"
		}
		fmt.Fprintf(errOut, "%s -> %s refused: %s%s\n", r.MessageID, d.Address, detail, draftNote(d))
	}
	return ok
}

// draftNote says the daemon held a typed send for the user's unfinished line, and for how long.
func draftNote(d msgDelivery) string {
	if d.WaitedForDraftMs <= 0 && !d.DraftExpired {
		return ""
	}
	held := fmt.Sprintf("held %.1fs for the user's unfinished line", float64(d.WaitedForDraftMs)/1000)
	if d.DraftExpired {
		held += "; they left it unsent, so the message was typed after their text"
	}
	return " [" + held + "]"
}

// ---- the command --------------------------------------------------------------------------------

func cmdMsg(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, msgUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runMsg(c, args[0], rest, asJSON, readStdin, os.Stdout, os.Stderr))
}

func readStdin() (string, error) {
	b, err := io.ReadAll(os.Stdin)
	return strings.TrimRight(string(b), "\r\n"), err
}

// runMsg is cmdMsg after the connection is open, returning the exit status; the tests drive it.
func runMsg(c caller, sub string, args []string, asJSON bool, stdin func() (string, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return 1
	}
	emit := func(raw json.RawMessage) { fmt.Fprintln(out, string(raw)) }

	switch sub {
	case "list", "ls":
		raw, err := c.Call("msg.directory", map[string]any{})
		if err != nil {
			return fail("%v", err)
		}
		if asJSON {
			emit(raw)
			return 0
		}
		var dir msgDirectory
		if err := json.Unmarshal(raw, &dir); err != nil {
			return fail("%v", err)
		}
		printDirectory(out, dir)
		return 0

	case "send", "reply":
		from, rest := takeStringFlag(args, "--from")
		thread, rest := takeStringFlag(rest, "--thread")
		force, rest := takeStringFlag(rest, "--force")
		typed, interrupt, noEnter := hasFlag(rest, "--typed"), hasFlag(rest, "--interrupt"), hasFlag(rest, "--no-enter")
		noPing := hasFlag(rest, "--no-ping")
		for _, f := range []string{"--typed", "--interrupt", "--no-enter", "--no-ping"} {
			rest = dropFlag(rest, f)
		}
		if len(rest) < 2 {
			return fail("usage: beaglectl msg %s <%s> <text…>", sub, map[bool]string{true: "messageId", false: "to"}[sub == "reply"])
		}
		text := strings.Join(rest[1:], " ")
		if text == "-" {
			var err error
			if text, err = stdin(); err != nil {
				return fail("%v", err)
			}
		}
		params := map[string]any{"text": text}
		if sub == "reply" {
			params["replyTo"] = rest[0]
		} else {
			params["to"] = rest[0]
		}
		if from != "" {
			params["from"] = from
		}
		if force != "" {
			params["force"] = force
		}
		if thread != "" {
			params["thread"] = thread
		}
		if noPing {
			params["noPing"] = true
		}
		if typed || interrupt || noEnter {
			params["mode"] = "typed"
			if interrupt {
				params["interrupt"] = true
			}
			if noEnter {
				params["submit"] = false
			}
		}
		reply, err := sendMessage(c, params)
		if err != nil {
			return fail("%s", msgRefusalText(err))
		}
		if asJSON {
			b, _ := json.Marshal(reply)
			emit(b)
			for _, d := range reply.Results {
				if !d.Delivered {
					return 1
				}
			}
			return 0
		}
		if !printDeliveries(out, errOut, reply) {
			return 1
		}
		return 0

	case "recv", "peek", "wait":
		as, rest := takeStringFlag(args, "--as")
		waitArg, rest := takeStringFlag(rest, "--wait")
		timeoutArg, rest := takeStringFlag(rest, "--timeout")
		maxArg, rest := takeStringFlag(rest, "--max")
		peek := sub != "recv" || hasFlag(rest, "--peek")
		rest = dropFlag(rest, "--peek")
		if len(rest) > 0 {
			return fail("unexpected argument %q", rest[0])
		}
		params := map[string]any{"peek": peek}
		if as != "" {
			params["as"] = as
		}
		if waitArg == "" {
			waitArg = timeoutArg
		}
		if sub == "wait" && waitArg == "" {
			waitArg = "600"
		}
		if waitArg != "" {
			secs, err := strconv.ParseFloat(waitArg, 64)
			if err != nil || secs < 0 {
				return fail("invalid wait %q", waitArg)
			}
			params["waitMs"] = int(secs * 1000)
		}
		if maxArg != "" {
			n, err := strconv.Atoi(maxArg)
			if err != nil || n < 1 {
				return fail("invalid --max %q", maxArg)
			}
			params["max"] = n
		}
		if sub == "wait" {
			params["max"] = 1
		}
		raw, err := c.Call("msg.recv", params)
		if err != nil {
			return fail("%s", msgRefusalText(err))
		}
		var reply msgRecvReply
		if err := json.Unmarshal(raw, &reply); err != nil {
			return fail("%v", err)
		}
		if asJSON {
			emit(raw)
		} else if sub == "wait" {
			if len(reply.Messages) > 0 {
				fmt.Fprintf(out, "%d message(s) waiting\n", reply.Remaining)
			}
		} else {
			printMessages(out, reply.Messages)
			if len(reply.Messages) == 0 && params["waitMs"] == nil {
				fmt.Fprintln(errOut, "no messages")
			}
		}
		if len(reply.Messages) == 0 && params["waitMs"] != nil {
			return exitTimedOut
		}
		return 0

	case "ack":
		as, rest := takeStringFlag(args, "--as")
		all := hasFlag(rest, "--all")
		rest = dropFlag(rest, "--all")
		params := map[string]any{}
		if as != "" {
			params["as"] = as
		}
		switch {
		case all:
			params["all"] = true
		case len(rest) > 0:
			params["ids"] = rest
		default:
			return fail("usage: beaglectl msg ack <messageId…> | --all")
		}
		raw, err := c.Call("msg.ack", params)
		if err != nil {
			return fail("%s", msgRefusalText(err))
		}
		if asJSON {
			emit(raw)
		} else {
			var r struct{ Acked, Remaining int }
			_ = json.Unmarshal(raw, &r)
			fmt.Fprintf(out, "acked %d, %d left\n", r.Acked, r.Remaining)
		}
		return 0

	case "channel":
		timeoutArg, rest := takeStringFlag(args, "--timeout")
		if len(rest) != 2 {
			return fail("usage: beaglectl msg channel signal|wait|lock|unlock <name> [--timeout <s>]")
		}
		method := map[string]string{"signal": "msg.signal", "wait": "msg.waitFor", "lock": "msg.lock", "unlock": "msg.unlock"}[rest[0]]
		if method == "" {
			return fail("unknown channel action %q", rest[0])
		}
		code, err := channelCall(c, method, rest[1], timeoutArg)
		if err != nil {
			return fail("%s", msgRefusalText(err))
		}
		return code

	default:
		return fail("unknown msg command %q\n%s", sub, msgUsage)
	}
}

// channelCall runs one wait-for action: 0 done, 124 timed out.
func channelCall(c caller, method, channel, timeoutArg string) (int, error) {
	params := map[string]any{"channel": channel}
	if timeoutArg != "" {
		secs, err := strconv.ParseFloat(timeoutArg, 64)
		if err != nil || secs < 0 {
			return 1, fmt.Errorf("invalid --timeout %q", timeoutArg)
		}
		params["waitMs"] = int(secs * 1000)
	}
	raw, err := c.Call(method, params)
	if err != nil {
		return 1, err
	}
	var r struct {
		OK       bool `json:"ok"`
		TimedOut bool `json:"timedOut"`
	}
	_ = json.Unmarshal(raw, &r)
	if r.TimedOut {
		return exitTimedOut, nil
	}
	return 0, nil
}

// directoryWindows is the distinct windows the directory names, in order: what `list-panes -a` walks.
func directoryWindows(dir msgDirectory) []string {
	seen := map[string]bool{}
	var out []string
	for _, r := range dir.Processes {
		if r.WindowID != nil && !seen[*r.WindowID] {
			seen[*r.WindowID] = true
			out = append(out, *r.WindowID)
		}
	}
	sort.SliceStable(out, func(i, j int) bool {
		a, _ := strconv.Atoi(strings.TrimPrefix(out[i], "@"))
		b, _ := strconv.Atoi(strings.TrimPrefix(out[j], "@"))
		return a < b
	})
	return out
}

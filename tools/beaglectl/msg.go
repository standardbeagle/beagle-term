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
// Identity: inside a BeagleTerm terminal the sender is always that terminal (BEAGLE_PROCESS_ID, else
// $TMUX_PANE) and --from/--as are refused, so an honest agent cannot claim to be another pane by
// accident. The daemon cannot verify the claim (any process of the user can reach its socket), so
// this is a convention for cooperating agents, not a security boundary.

const msgUsage = `Usage:
  beaglectl msg list [--json]                       Every process you can message: address, window, state, unread
  beaglectl msg send <to> <text…> [options]         Send a message (text "-" reads stdin)
      <to>: %N (pane) | @N (every pane in that window but you) | * (everyone but you) | processId | name
      --typed       type it into the target's terminal instead of its mailbox (agent TUIs; refused unless
                    the target is idle or waiting on input)
      --interrupt   type it even while the target is busy      --no-enter   type without pressing Enter
      --thread <t>  thread id                                   --json       the daemon's reply
  beaglectl msg reply <messageId> <text…> [--typed] To the sender of that message, in its thread
  beaglectl msg recv [--wait <s>] [--max <n>] [--peek] [--json]   Read (and remove) your messages
  beaglectl msg peek [--max <n>] [--json]           Read without removing; then msg ack
  beaglectl msg ack <messageId…> | --all            Remove messages you have handled
  beaglectl msg wait [--timeout <s>]                Block until your mailbox has a message (0; 124 timed out)
  beaglectl msg channel signal|wait|lock|unlock <name> [--timeout <s>]   tmux wait-for channels
  Outside a BeagleTerm terminal, name yourself with --from <who> (send) / --as <who> (recv, peek, ack, wait).
  All take --host like "op".`

// caller is a daemon connection (*Client, or a fake in tests).
type caller interface {
	Call(method string, params any) (json.RawMessage, error)
}

// msgIdentity is the process this program runs in, as the daemon knows it: the process id the daemon
// put in its environment, else the tmux pane id. "" outside a BeagleTerm terminal.
func msgIdentity(getenv func(string) string) string {
	if id := strings.TrimSpace(getenv("BEAGLE_PROCESS_ID")); id != "" {
		return id
	}
	return strings.TrimSpace(getenv("TMUX_PANE"))
}

// resolveSelf picks who the caller is: its terminal's identity, or the --from/--as it names when it runs
// in none. Naming someone else from inside a terminal is refused. remote is true when the caller dialled
// another daemon explicitly: its own identity belongs to the daemon that started it, not that one.
func resolveSelf(getenv func(string) string, named string, remote bool) (string, error) {
	own := ""
	if !remote {
		own = msgIdentity(getenv)
	}
	switch {
	case own == "":
		return named, nil
	case named == "" || named == own:
		return own, nil
	default:
		return "", fmt.Errorf("you are %s (this terminal); --from/--as are only for callers outside a BeagleTerm terminal", own)
	}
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

// sendMessage sends, then — for a typed message only — retries once the recipients whose terminal
// another agent's client holds, naming those holders (`force`) and keeping the message id (`retryOf`).
// That is the rule `tmux send-keys` follows: the sender named the target, which is the intent the
// ownership guard asks for. A terminal the user's window holds comes back "user-held" with no holder
// and is never retried: that takes the user's Allow (`force: "user"`), not the sender's. A mailbox
// delivery never touches a terminal, so it is never refused that way.
func sendMessage(c caller, params map[string]any) (*msgSendReply, error) {
	raw, err := c.Call("msg.send", params)
	if err != nil {
		return nil, err
	}
	var reply msgSendReply
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	var held, holders []string
	seen := map[string]bool{}
	for _, d := range reply.Results {
		if d.Reason == "held" && d.HolderClientID != "" {
			held = append(held, d.Address)
			if !seen[d.HolderClientID] {
				seen[d.HolderClientID] = true
				holders = append(holders, d.HolderClientID)
			}
		}
	}
	if len(held) == 0 {
		return &reply, nil
	}
	retry := map[string]any{}
	for k, v := range params {
		retry[k] = v
	}
	delete(retry, "replyTo") // the recipients are named now; the thread rides retryOf
	retry["to"] = held
	retry["force"] = holders
	retry["retryOf"] = reply.MessageID
	raw, err = c.Call("msg.send", retry)
	if err != nil {
		return &reply, nil // the first answer still says what happened to each recipient
	}
	var second msgSendReply
	if json.Unmarshal(raw, &second) != nil {
		return &reply, nil
	}
	byAddr := map[string]msgDelivery{}
	for _, d := range second.Results {
		byAddr[d.Address] = d
	}
	for i, d := range reply.Results {
		if r, ok := byAddr[d.Address]; ok {
			reply.Results[i] = r
		}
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

func printDirectory(w io.Writer, dir msgDirectory, self string) {
	tw := tabwriter.NewWriter(w, 0, 2, 2, ' ', 0)
	fmt.Fprintln(tw, "ADDRESS\tWINDOW\tKIND\tSTATE\tTYPED\tUNREAD\tNAME\tDESKTOP")
	for _, r := range dir.Processes {
		addr := r.Address
		if self != "" && (self == r.ProcessID || self == r.Address) {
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
			fmt.Fprintf(out, "%s -> %s (%s)\n", r.MessageID, d.Address, d.Mode)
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
			detail = "held by client " + d.HolderClientID
		}
		fmt.Fprintf(errOut, "%s -> %s refused: %s\n", r.MessageID, d.Address, detail)
	}
	return ok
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
	remote := host != "" // --host or BEAGLE_HOST: another daemon, where this terminal's identity means nothing
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runMsg(c, args[0], rest, asJSON, remote, os.Getenv, readStdin, os.Stdout, os.Stderr))
}

func readStdin() (string, error) {
	b, err := io.ReadAll(os.Stdin)
	return strings.TrimRight(string(b), "\r\n"), err
}

// runMsg is cmdMsg after the connection is open, returning the exit status; the tests drive it.
func runMsg(c caller, sub string, args []string, asJSON, remote bool, getenv func(string) string,
	stdin func() (string, error), out, errOut io.Writer) int {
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
		self, _ := resolveSelf(getenv, "", remote)
		printDirectory(out, dir, self)
		return 0

	case "send", "reply":
		from, rest := takeStringFlag(args, "--from")
		thread, rest := takeStringFlag(rest, "--thread")
		typed, interrupt, noEnter := hasFlag(rest, "--typed"), hasFlag(rest, "--interrupt"), hasFlag(rest, "--no-enter")
		for _, f := range []string{"--typed", "--interrupt", "--no-enter"} {
			rest = dropFlag(rest, f)
		}
		if len(rest) < 2 {
			return fail("usage: beaglectl msg %s <%s> <text…>", sub, map[bool]string{true: "messageId", false: "to"}[sub == "reply"])
		}
		self, err := resolveSelf(getenv, from, remote)
		if err != nil {
			return fail("%v", err)
		}
		text := strings.Join(rest[1:], " ")
		if text == "-" {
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
		if self != "" {
			params["from"] = self
		}
		if thread != "" {
			params["thread"] = thread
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
		self, err := resolveSelf(getenv, as, remote)
		if err != nil {
			return fail("%v", err)
		}
		if self == "" {
			return fail("not in a BeagleTerm terminal: name the mailbox with --as <%%N|processId>")
		}
		params := map[string]any{"as": self, "peek": peek}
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
		self, err := resolveSelf(getenv, as, remote)
		if err != nil {
			return fail("%v", err)
		}
		if self == "" {
			return fail("not in a BeagleTerm terminal: name the mailbox with --as <%%N|processId>")
		}
		params := map[string]any{"as": self}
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

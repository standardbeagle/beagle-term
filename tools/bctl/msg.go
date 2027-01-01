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
	"time"
)

// `bctl msg` — the processes of one session-server daemon listing and messaging each other
// (docs/features/process-messaging.md). The daemon holds the mailboxes; this is a thin client over
// msg.directory / msg.send / msg.recv / msg.ack and the wait-for channels.
//
// Identity is the daemon's: it knows which terminal is calling from the BEAGLE_PROCESS_TOKEN bctl
// sends (client.go; CallerIdentity in the daemon). --from / --as are passed through as a claim the
// daemon checks against that token - it refuses one naming another terminal, and acts as nobody for a
// caller with no token - and bctl decides nothing about who it is.

const msgUsage = `Usage:
  bctl msg list [--json]                       Every process you can message: address, window, state, unread
  bctl msg send <to> <text…> [options]         Send a message (text "-" reads stdin)
      <to>: %N (pane) | @N (every pane in that window but you) | * (everyone but you) | processId | name
      --typed       type it into the target's terminal instead of its mailbox (agent TUIs; refused unless
                    the target is idle or waiting on input)
      --interrupt   type it even while the target is busy      --no-enter   type without pressing Enter
      --when-ready  typed, held by the session server until the target is idle or waiting on input (and
                    the user has no unsent line there), then typed with its Enter confirmed (pressed again
                    while the agent's input box still holds it). Answers "queued" at once when it has to wait;
                    the outcome comes later as a message.typed event, and in your mailbox if it was not typed.
      --timeout <d> --when-ready only: how long it may be held (30s, 10m, 2h; default 30m, at most 24h)
      --thread <t>  thread id                                   --json       the daemon's reply
      --no-ping     mailbox only: do not have the daemon type "you have mail" into the recipient when it
                    is an idle agent (it is told by default; see the beagleterm-messaging skill)
      --force <clientId>   typed only: type into a terminal another agent's client holds (the refusal
                    names it; your own team's panes need no force)
      <to> may also be host/target: a process on another host the BeagleTerm window reaches (msg peers). When that
                    host is away the message is kept and delivered, once, when a window is connected to it again;
                    the answer says "queued: not delivered yet". If it never arrives you get a message saying so.
                    A secret in the text is removed, and both of you are told; use bctl secret instead.
      --now         host/target only: refuse instead of keeping it when that host is not connected
  bctl msg reply <messageId> <text…> [--typed] To the sender of that message, in its thread (any host)
  bctl msg peers [--agents] [--json]           Every process on every host the window reaches; agents marked
  bctl msg deliver --to <x> [--from-label <tool>] [--thread <t>] [--json] -- <text…>
                    One message into the mailbox of the agent in a terminal, never typed: <x> is a processId, an
                    OS pid (the agent's own or its shell's), a name, self (your terminal) or host/target.
                    Prints "<id> queued|delivered <address>"; failed exits 1. For tools such as agnt:
                    docs/guides/deliver-to-agent.md
  bctl msg status <messageId…> [--json]        queued | read (via recv, ack, hook, socket) | dropped | unknown;
                    delivered: an answer of the user's its agent was shown, in a turn that still runs;
                    for another host also delivered | refused | expired (given up after 90 days) | uncertain (it may
                    or may not have arrived, and was not sent again)
  bctl msg hook <event>                        The beagleterm plugin's Claude Code hooks (session-start,
                    user-prompt-submit, post-tool-use, stop): hands your unread mail to the agent, then acks it
  bctl msg recv [--wait <s>] [--max <n>] [--peek] [--json]   Read (and remove) your messages
  bctl msg peek [--max <n>] [--json]           Read without removing; then msg ack
  bctl msg ack <messageId…> | --all            Remove messages you have handled
  bctl msg wait [--timeout <s>]                Block until your mailbox has a message (0; 124 timed out)
  bctl msg channel signal|wait|lock|unlock <name> [--timeout <s>]   tmux wait-for channels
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
	// The host a relayed message came from, as the window named it; empty for this host.
	Host string `json:"host,omitempty"`
	// A tool's own name for itself (--from-label): a claim.
	Label string `json:"label,omitempty"`
	// The sending process is the one its token proves.
	Verified bool `json:"verified,omitempty"`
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
	// --when-ready: held by the daemon until the target is ready (reason "queued"), for at most TimeoutMs.
	Queued    bool  `json:"queued,omitempty"`
	TimeoutMs int64 `json:"timeoutMs,omitempty"`
	// --when-ready, typed: how many Enters it took, and whether the input box let go of it (nil: no box to read).
	EnterPresses int   `json:"enterPresses,omitempty"`
	Submitted    *bool `json:"submitted,omitempty"`
	WaitedMs     int64 `json:"waitedMs,omitempty"`
	// Typed mode: the text reached the terminal (true even when its Enter did not take).
	Typed *bool `json:"typed,omitempty"`
	// Queued: the user's window holds the target, and the user is asked to allow it once it is ready.
	AsksUser bool `json:"asksUser,omitempty"`
	// What stands where the agent's input box would be ("" when there is only no box to see): the line was not typed into it.
	InTheWay *string `json:"inTheWay,omitempty"`
	// The daemon's own words for a refusal or a hold, with what the sender can do.
	Note string `json:"note,omitempty"`
	// queued (in the mailbox, or held to be typed) | delivered (typed) | failed; then msg status.
	Status string `json:"status,omitempty"`
	// What looked like a secret was taken out of the text; Note says so and what to do instead.
	Redacted bool `json:"redacted,omitempty"`
	// The host a cross-host recipient runs on.
	Host string `json:"host,omitempty"`
}

// accepted is a delivery that needs nothing more from the sender: delivered, queued to be typed when ready, or kept for a host that is away.
func (d msgDelivery) accepted() bool { return d.Delivered || d.Queued }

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
	// The agent CLI the daemon recognises in it (claude, codex, ...), else null.
	Agent *string `json:"agent"`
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
//
// A daemon that is still taking over its terminals after a crash may not know the recipient yet. It refuses the whole
// send ("starting"; nothing was sent), which is asked again here, for startingWait at most.
func sendMessage(c caller, params map[string]any) (*msgSendReply, error) {
	var rpc *RPCError
	raw, err := c.Call("msg.send", params)
	for until := time.Now().Add(startingWait); errors.As(err, &rpc) && rpc.Reason() == "starting" && time.Now().Before(until); {
		time.Sleep(startingEvery)
		raw, err = c.Call("msg.send", params)
	}
	if err != nil {
		return nil, err
	}
	var reply msgSendReply
	if err := json.Unmarshal(raw, &reply); err != nil {
		return nil, err
	}
	return &reply, nil
}

// Variables for the tests.
var startingWait, startingEvery = 30 * time.Second, time.Second

// parseMsgTimeout reads --timeout: a duration (30s, 10m, 2h) or plain seconds; positive.
func parseMsgTimeout(s string) (time.Duration, error) {
	if secs, err := strconv.ParseFloat(s, 64); err == nil {
		if secs <= 0 {
			return 0, fmt.Errorf("invalid --timeout %q: must be positive", s)
		}
		return time.Duration(secs * float64(time.Second)), nil
	}
	d, err := time.ParseDuration(s)
	if err != nil || d <= 0 {
		return 0, fmt.Errorf("invalid --timeout %q (use 30s, 10m, 2h)", s)
	}
	return d, nil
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
	if s.Label != "" {
		who += " [label " + s.Label + ", claimed]"
	}
	// An unproven client (no terminal token) is recorded as its connection; say so. An older daemon sends
	// no verified field at all, so a terminal address is never marked.
	if !s.Verified && strings.HasPrefix(s.Address, "client:") {
		who += " [unverified]"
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

// ackRead tells the daemon that messages read with willAck were shown: only now do they leave the mailbox.
// A daemon from before willAck removed them when it replied, and acks none.
func ackRead(call func(string, any) (json.RawMessage, error), messages []msgMessage, as string) error {
	if len(messages) == 0 {
		return nil
	}
	ids := make([]string, len(messages))
	for i, m := range messages {
		ids[i] = m.MessageID
	}
	_, err := call("msg.ack", withClaim(map[string]any{"ids": ids, "via": "recv"}, "as", as))
	return err
}

// printDeliveries reports each recipient; false when any was refused.
func printDeliveries(out, errOut io.Writer, r *msgSendReply) bool {
	ok := true
	for _, d := range r.Results {
		if d.Delivered {
			fmt.Fprintf(out, "%s -> %s (%s)%s%s%s\n", r.MessageID, d.Address, d.Mode, draftNote(d), submitNote(d), deliveredNote(d))
			continue
		}
		if d.Queued && d.Mode == "mailbox" {
			fmt.Fprintf(out, "%s -> %s queued: %s\n", r.MessageID, d.Address, firstNonEmpty(d.Note, "not delivered yet"))
			continue
		}
		if d.Queued && d.InTheWay != nil && d.Note != "" {
			fmt.Fprintf(out, "%s -> %s %s\n", r.MessageID, d.Address, d.Note)
			continue
		}
		if d.Queued {
			asks := ""
			if d.AsksUser {
				asks = "; the user's window holds it, so the user will be asked to allow it then (not now)"
			}
			fmt.Fprintf(out, "%s -> %s queued: typed when it is idle or waiting on input (up to %s)%s\n",
				r.MessageID, d.Address, time.Duration(d.TimeoutMs)*time.Millisecond, asks)
			continue
		}
		ok = false
		detail := d.Reason
		switch d.Reason {
		case "busy":
			detail = "busy (" + d.State + "); use --when-ready to have it typed when it is next ready, --interrupt to type anyway, or send it to the mailbox"
		case "timed-out":
			detail = "not idle or waiting on input in time (last " + d.State + ")"
		case "draft-present":
			detail = "the user had an unsent line in it the whole time"
		case "not-submitted":
			detail = fmt.Sprintf("typed, but still in its input box after %d Enter presses", d.EnterPresses)
		case "queue-full":
			detail = "too many messages already waiting for it; try later or use the mailbox"
		case "uncertain", "expired":
			detail = d.Note
		case "not-saved":
			detail = "that host's session server could not save it (its disk is full or cannot be written); send it again once that is fixed"
		case "starting":
			detail = "that host's session server is still taking over its terminals; send it again in a moment"
		case "upgrading":
			detail = "that host's session server is handing over to a newer one; send it again in a few seconds"
		case "no-terminal":
			detail = "has no terminal to type into; send it to the mailbox"
		case "held":
			detail = "held by client " + d.HolderClientID + "; to type into it anyway: --force " + d.HolderClientID
		case "user-held":
			detail = "the user's window holds it; resend with force \"user\" to ask the user to allow it in the window, or use the mailbox"
		}
		fmt.Fprintf(errOut, "%s -> %s refused: %s%s\n", r.MessageID, d.Address, detail, draftNote(d))
	}
	return ok
}

// deliveredNote is the daemon's word on a message that arrived: the recipient is idle and what happens now, or it got less
// than was written.
func deliveredNote(d msgDelivery) string {
	if d.Note == "" {
		return ""
	}
	return " [" + d.Note + "]"
}

// submitNote says how a typed message's Enter went.
func submitNote(d msgDelivery) string {
	switch {
	case d.EnterPresses == 0 && d.Submitted != nil && !*d.Submitted:
		return " [typed, but NOT submitted]" // no Enter was pressed; the daemon's note, printed after this, says why
	case d.EnterPresses == 0:
		return ""
	case d.Submitted == nil:
		return " [submitted unconfirmed: no input box to read]"
	case !*d.Submitted:
		return fmt.Sprintf(" [typed, but NOT submitted: still in its input box after %d Enter presses; do not resend it, ask the user to press Enter]", d.EnterPresses)
	case d.EnterPresses > 1:
		return fmt.Sprintf(" [submitted after %d Enter presses]", d.EnterPresses)
	}
	return ""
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

func init() {
	declareTargets("msg", map[string]int{"send": 1, "reply": 1, "ack": 1, "status": 1, "channel": 2})
}

func cmdMsg(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, msgUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	if args[0] == "hook" {
		cmdMsgHook(args[1:])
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
	f := followReplace(c, func() (*Client, error) { return connectForOp(host) })
	defer f.Close()
	os.Exit(runMsg(f, args[0], rest, asJSON, readStdin, os.Stdout, os.Stderr))
}

func readStdin() (string, error) {
	b, err := io.ReadAll(os.Stdin)
	return strings.TrimRight(string(b), "\r\n"), err
}

// runMsg is cmdMsg after the connection is open, returning the exit status; the tests drive it.
func runMsg(c caller, sub string, args []string, asJSON bool, stdin func() (string, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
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
		timeoutArg, rest := takeStringFlag(rest, "--timeout")
		typed, interrupt, noEnter := hasFlag(rest, "--typed"), hasFlag(rest, "--interrupt"), hasFlag(rest, "--no-enter")
		noPing, whenReady := hasFlag(rest, "--no-ping"), hasFlag(rest, "--when-ready")
		now := hasFlag(rest, "--now")
		for _, f := range []string{"--typed", "--interrupt", "--no-enter", "--no-ping", "--when-ready", "--now"} {
			rest = dropFlag(rest, f)
		}
		if whenReady && interrupt {
			return fail("--when-ready waits for the target to be ready; --interrupt types now: pick one")
		}
		if timeoutArg != "" && !whenReady {
			return fail("--timeout is for --when-ready")
		}
		var timeoutMs int64
		if timeoutArg != "" {
			d, err := parseMsgTimeout(timeoutArg)
			if err != nil {
				return fail("%v", err)
			}
			timeoutMs = d.Milliseconds()
		}
		if len(rest) < 2 {
			return fail("usage: bctl msg %s <%s> <text…>", sub, map[bool]string{true: "messageId", false: "to"}[sub == "reply"])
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
		if now {
			params["now"] = true
		}
		if noPing {
			params["noPing"] = true
		}
		if typed || interrupt || noEnter || whenReady {
			params["mode"] = "typed"
			if whenReady {
				params["whenReady"] = true
				if timeoutMs > 0 {
					params["timeoutMs"] = timeoutMs
				}
			}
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
				if !d.accepted() {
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
		// willAck: what is handed over stays in the mailbox until the ack below, after it was printed.
		params := map[string]any{"peek": peek}
		if !peek {
			params["willAck"] = true
		}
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
		if !peek {
			if err := ackRead(c.Call, reply.Messages, as); err != nil {
				fmt.Fprintf(errOut, "bctl msg recv: these may be shown again: %s\n", msgRefusalText(err))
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
			return fail("usage: bctl msg ack <messageId…> | --all")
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
			return fail("usage: bctl msg channel signal|wait|lock|unlock <name> [--timeout <s>]")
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
		if code, ok := runMsgBridge(c, sub, args, asJSON, stdin, out, errOut); ok {
			return code
		}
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

package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"regexp"
	"strings"
	"text/tabwriter"
)

// The mailbox beyond one host and into an agent without typing (docs/guides/deliver-to-agent.md):
//
//   msg deliver   the entry point for tools such as agnt: one message to the agent in a terminal, named by
//                 processId, OS pid, name, `self` or host/target; answers queued / delivered / failed with an id.
//   msg status    what became of a message: queued, read (and how), dropped.
//   msg peers     every process on every host the BeagleTerm window reaches, agents marked.
//   msg hook      the beagleterm plugin's Claude Code hooks: hand unread mail to the agent as context (or as the
//                 reason a Stop is blocked), then ack it.
//
// Every decision — who the sender is, which terminal a pid belongs to, which host a name means, how a message
// is framed for an agent — is the daemon's (MessageRpcHandler.Bridge, AgentMessageFraming). This only relays.

var allDigits = regexp.MustCompile(`^[0-9]+$`)

// deliverTarget is the daemon's address for a deliver --to: a bare number is an OS pid.
func deliverTarget(to string) string {
	if allDigits.MatchString(to) {
		return "pid:" + to
	}
	return to
}

// deliverStatus is a send reply's one-word outcome for a single recipient: queued, delivered or failed.
func deliverStatus(r *msgSendReply) (string, msgDelivery) {
	if len(r.Results) == 0 {
		return "failed", msgDelivery{}
	}
	d := r.Results[0]
	switch {
	case d.Status != "":
		return d.Status, d
	case d.Delivered && d.Mode == "mailbox", d.Queued:
		return "queued", d
	case d.Delivered:
		return "delivered", d
	}
	return "failed", d
}

type msgStatusRecipient struct {
	To        string `json:"to"`
	ProcessID string `json:"processId"`
	State     string `json:"state"`
	At        string `json:"at"`
	Via       string `json:"via"`
}

type msgStatusRow struct {
	MessageID  string               `json:"messageId"`
	State      string               `json:"state"`
	Reason     string               `json:"reason"`
	Note       string               `json:"note"`
	Recipients []msgStatusRecipient `json:"recipients"`
}

type msgPeerHost struct {
	Host      string      `json:"host"`
	Label     string      `json:"label"`
	Self      bool        `json:"self"`
	Reason    string      `json:"reason"`
	Processes []msgDirRow `json:"processes"`
}

type msgPeers struct {
	Hosts []msgPeerHost `json:"hosts"`
	Note  string        `json:"note"`
}

// runMsgBridge handles deliver / status / peers; ok is false for a sub it does not know.
func runMsgBridge(c caller, sub string, args []string, asJSON bool, stdin func() (string, error), out, errOut io.Writer) (int, bool) {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	switch sub {
	case "deliver":
		to, rest := takeStringFlag(args, "--to")
		label, rest := takeStringFlag(rest, "--from-label")
		thread, rest := takeStringFlag(rest, "--thread")
		if len(rest) > 0 && rest[0] == "--" {
			rest = rest[1:]
		}
		if to == "" || len(rest) == 0 {
			return fail("usage: bctl msg deliver --to <processId|pid|name|self|host/target> [--from-label <tool>] -- <text…>"), true
		}
		text := strings.Join(rest, " ")
		if text == "-" {
			var err error
			if text, err = stdin(); err != nil {
				return fail("%v", err), true
			}
		}
		params := map[string]any{"to": deliverTarget(to), "text": text}
		if label != "" {
			params["label"] = label
		}
		if thread != "" {
			params["thread"] = thread
		}
		reply, err := sendMessage(c, params)
		if err != nil {
			if asJSON {
				b, _ := json.Marshal(map[string]any{"status": "failed", "error": msgRefusalText(err)})
				fmt.Fprintln(out, string(b))
			}
			return fail("%s", msgRefusalText(err)), true
		}
		status, d := deliverStatus(reply)
		if asJSON {
			b, _ := json.Marshal(map[string]any{"messageId": reply.MessageID, "status": status, "to": d.Address, "results": reply.Results})
			fmt.Fprintln(out, string(b))
		} else if status == "failed" {
			fmt.Fprintf(errOut, "%s failed: %s\n", reply.MessageID, firstNonEmpty(d.Note, d.Reason, "refused"))
		} else {
			fmt.Fprintf(out, "%s %s %s\n", reply.MessageID, status, d.Address)
			// Kept for a host that is away, or not all of the text was sent: said beside the line tools read, which stays as it was.
			if (d.Queued || d.Redacted) && d.Note != "" {
				fmt.Fprintf(errOut, "bctl: %s\n", d.Note)
			}
		}
		if status == "failed" {
			return 1, true
		}
		return 0, true

	case "status":
		if len(args) == 0 {
			return fail("usage: bctl msg status <messageId…>"), true
		}
		raw, err := c.Call("msg.status", map[string]any{"ids": args})
		if err != nil {
			return fail("%s", msgRefusalText(err)), true
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0, true
		}
		var r struct {
			Messages []msgStatusRow `json:"messages"`
		}
		if err := json.Unmarshal(raw, &r); err != nil {
			return fail("%v", err), true
		}
		for _, m := range r.Messages {
			line := m.MessageID + " " + m.State
			if m.Reason != "" {
				line += " (" + m.Reason + ")"
			}
			if m.Note != "" {
				line += ": " + m.Note
			}
			for _, rc := range m.Recipients {
				line += fmt.Sprintf("  %s:%s", rc.To, rc.State)
				if rc.Via != "" {
					line += " via " + rc.Via
				}
			}
			fmt.Fprintln(out, line)
		}
		return 0, true

	case "peers":
		agentsOnly := hasFlag(args, "--agents")
		raw, err := c.Call("msg.directory", map[string]any{"allHosts": true})
		if err != nil {
			return fail("%s", msgRefusalText(err)), true
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
			return 0, true
		}
		var peers msgPeers
		if err := json.Unmarshal(raw, &peers); err != nil {
			return fail("%v", err), true
		}
		printPeers(out, peers, agentsOnly)
		if peers.Note == "no-window" {
			fmt.Fprintln(errOut, "bctl: no BeagleTerm window is attached to this host's session server, so only this host is listed")
		}
		return 0, true
	}
	return 0, false
}

// printPeers lists every host's processes; an address on another host is shown as host/address, the
// form msg send and deliver take.
func printPeers(w io.Writer, peers msgPeers, agentsOnly bool) {
	tw := tabwriter.NewWriter(w, 0, 2, 2, ' ', 0)
	fmt.Fprintln(tw, "ADDRESS\tHOST\tAGENT\tSTATE\tUNREAD\tNAME\tDESKTOP")
	for _, h := range peers.Hosts {
		hostName := firstNonEmpty(h.Label, h.Host, "this host")
		if h.Reason != "" {
			fmt.Fprintf(tw, "-\t%s\t-\t%s\t-\t-\t-\n", hostName, "unreachable ("+h.Reason+")")
			continue
		}
		for _, r := range h.Processes {
			agent := ""
			if r.Agent != nil {
				agent = *r.Agent
			}
			if agentsOnly && agent == "" {
				continue
			}
			addr := r.Address
			if !h.Self && h.Host != "" {
				addr = h.Host + "/" + addr
			}
			if r.You {
				addr += " (you)"
			}
			desk := "-"
			if r.Desktop != nil {
				desk = r.Desktop.Name
			}
			fmt.Fprintf(tw, "%s\t%s\t%s\t%s\t%d\t%s\t%s\n", addr, hostName, firstNonEmpty(agent, "-"), r.State, r.Unread, r.label(), desk)
		}
	}
	tw.Flush()
}

// ---- the plugin's hooks -------------------------------------------------------------------------

// msgHookEvents maps `bctl msg hook <event>` to Claude Code's hook event name.
var msgHookEvents = map[string]string{
	"session-start":      "SessionStart",
	"user-prompt-submit": "UserPromptSubmit",
	"post-tool-use":      "PostToolUse",
	"stop":               "Stop",
}

// ClaudeMessagingSocketEnv is the inbox socket Claude Code exports to its hooks (documented; see
// docs/guides/deliver-to-agent.md). The daemon decides whether to use it (BEAGLE_CC_SOCKET=on).
const ClaudeMessagingSocketEnv = "CLAUDE_CODE_MESSAGING_SOCKET"

// msgHook runs `bctl msg hook <event>` and returns the exit code, which is always 0: a hook must never
// fail the agent's turn. Outside a BeagleTerm terminal (no token) it does nothing and prints nothing.
//
// It reads the terminal's mail framed for an agent (msg.recv render "agent", a peek), prints it as Claude
// Code's hook output for the event — additionalContext, or for Stop a block whose reason is the mail, so an
// agent about to go idle reads it first — and acks exactly those messages (via "hook") once that output is
// written. A Stop with nothing unread prints nothing and lets the agent stop.
func msgHook(args []string, in io.Reader, out, errOut io.Writer, getenv func(string) string, connect func() (hookCaller, error)) int {
	if len(args) != 1 || msgHookEvents[args[0]] == "" {
		fmt.Fprintln(errOut, "bctl: usage: bctl msg hook session-start|user-prompt-submit|post-tool-use|stop (reads the hook's JSON on stdin)")
		return 0
	}
	// The hook's input: a tool call inside a subagent carries its agent_id. The mail is the main agent's
	// (the terminal's), so a subagent's round must not consume it; the main agent's next hook hands it over.
	var input struct {
		AgentID string `json:"agent_id"`
	}
	raw, err := readHookInput(in, hookInputLimit)
	if err != nil {
		// Without the input this cannot tell a subagent's call from the main agent's, so it hands nothing over.
		fmt.Fprintf(errOut, "bctl: msg hook: %v; no mail handed over\n", err)
		return 0
	}
	_ = json.Unmarshal(raw, &input)
	if getenv(ProcessTokenEnv) == "" || input.AgentID != "" {
		return 0
	}
	c, err := connect()
	if err != nil {
		return 0
	}
	defer c.Close()
	event := args[0]
	if event == "session-start" {
		if sock := getenv(ClaudeMessagingSocketEnv); sock != "" {
			// The daemon refuses unless BEAGLE_CC_SOCKET=on and the socket's listener is in this terminal.
			_, _ = c.Call("msg.registerInbox", map[string]any{"socket": sock})
		}
	}
	// hook: where the agent's turn is. An answer to its own question it is shown counts as heard when a turn ends, and is
	// shown again at the next session start when the turn did not (a crash, a resume, a compaction), never at a prompt.
	reply, err := c.Call("msg.recv", map[string]any{"render": "agent", "peek": true, "max": 50, "hook": event})
	if err != nil {
		return 0
	}
	var r struct {
		Messages []msgMessage `json:"messages"`
		Context  string       `json:"context"`
	}
	if json.Unmarshal(reply, &r) != nil || r.Context == "" || len(r.Messages) == 0 {
		return 0
	}
	var output any
	if event == "stop" {
		output = map[string]any{"decision": "block", "reason": r.Context}
	} else {
		output = map[string]any{"hookSpecificOutput": map[string]any{"hookEventName": msgHookEvents[event], "additionalContext": r.Context}}
	}
	b, err := json.Marshal(output)
	if err != nil {
		return 0
	}
	if _, err := fmt.Fprintln(out, string(b)); err != nil {
		return 0 // not shown, so not acked: the next hook hands it over again
	}
	ids := make([]string, 0, len(r.Messages))
	for _, m := range r.Messages {
		ids = append(ids, m.MessageID)
	}
	if _, err := c.Call("msg.ack", map[string]any{"ids": ids, "via": "hook"}); err != nil {
		fmt.Fprintf(errOut, "bctl: msg hook: ack failed (%v); the messages may be shown again\n", err)
	}
	return 0
}

func cmdMsgHook(args []string) {
	os.Exit(msgHook(args, os.Stdin, os.Stdout, os.Stderr, os.Getenv, func() (hookCaller, error) { return ConnectDaemon() }))
}

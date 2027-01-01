package main

import (
	"encoding/json"
	"errors"
)

// The process-messaging MCP tools (docs/features/process-messaging.md). Who the agent is, is the
// daemon's answer: the server inherits its terminal's BEAGLE_PROCESS_TOKEN and every msg.* call carries
// it (client.go). An `as` the agent names is passed through as a claim the daemon checks against it.

// withClaim adds the identity a caller named under key, only when it named one. Shared by the msg and
// surface tools and their CLI twins, so none of them works out an identity of its own.
func withClaim(params map[string]any, key, claimed string) map[string]any {
	if claimed != "" {
		params[key] = claimed
	}
	return params
}

func messagingMCPTools() []mcpTool {
	asProp := str("Rarely needed: you are the terminal this server runs in, which the daemon knows from its token. " +
		"A value naming another terminal is refused; outside a BeagleTerm terminal you have no mailbox or surfaces.")
	return []mcpTool{
		{
			Name: "process_list",
			Description: "List every process on the daemon you can message: its address (%N pane id, else processId), " +
				"window (@N — a team's panes share one), kind (pty terminal or pipes process), state (needs-input, " +
				"working, idle, unknown), why (one line: is it stuck, and on what - e.g. \"Working · waiting on 2 build runs queued on build-a (memory full, #4 in line) · last activity 3m ago\"), title, cwd, desktop, unread mailbox count, and accepts.typed — whether a " +
				"typed message would be accepted right now, agent — the agent CLI running in it (claude, codex, ...), and promptCache — where its last model reply is known: state (warm, lapsing, lapsed, unknown), " +
				"contextTokens, warmUntil, and warns=true when a message to it makes it re-read a large context at full price. " +
				"Your own row is the one whose processId is BEAGLE_PROCESS_ID. all_hosts=true lists every host the " +
				"BeagleTerm window reaches instead ({hosts: [{host, label, self, processes}]}): address a process on " +
				"another host as host/address in message_send.",
			InputSchema: schema(map[string]map[string]any{
				"all_hosts": flag("List every host the BeagleTerm window reaches, not only this one."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				if boolArg(a, "all_hosts") {
					params["allHosts"] = true
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("msg.directory", params)
					return string(r), err
				})
			},
		},
		{
			Name: "message_send",
			Description: "Send a message to another process - use it to ask, answer or hand off to another agent instead of typing into its terminal " +
				"or asking the user to relay. mode \"mailbox\" (the default) queues it on the daemon until " +
				"the recipient reads it with message_read: it never interrupts, waits out a busy recipient, and is the " +
				"right choice for anything that runs bctl or these tools. mode \"typed\" types one line " +
				"`[from %3 you | m12] text` into the recipient's terminal and presses Enter: use it only for a program " +
				"that reads nothing but its own screen (another agent's prompt), or to tell an agent to check its " +
				"mailbox. Typed is refused unless the target is at its prompt: idle, needs-input, or working only in the background " +
				"(its turn over, only subagents/shells it started still running) (interrupt=true overrides), and " +
				"for pipes processes. While the user has an unfinished line in that terminal, typed waits (even with " +
				"interrupt) until they send or clear it, or up to a minute after their last key; the result's " +
				"waitedForDraftMs says it held, draftExpired that it went in after their unsent line. A terminal of your own team (same tmux session, report-to link) takes it whoever holds it; " +
				"one another agent holds is refused naming that holder (force: its id, only after telling the user), and one " +
				"the user's window holds needs the user's Allow (force \"user\"; with when_ready the question appears only once " +
				"the target is ready, and a queued result says asksUser=true). The Enter is sent on its own and confirmed " +
				"(pressed again while the agent's input box still holds the line): submitted=false (reason not-submitted) is " +
				"still delivered, the text is in the box, so never resend it. While an agent shows a dialog, a permission prompt or a " +
				"question, or no input box, nothing is typed: the result is queued=true with inTheWay (what stands there), the message " +
				"lies in its mailbox and is typed when the box is back; do not resend it. Each result's note says what happened in words. " +
				"to: %N, a processId, @N (every pane in that window except you), \"*\" (everyone but you), a " +
				"unique name, or host/target for a process on another host (process_list all_hosts=true; mailbox only, " +
				"carried by the BeagleTerm window; when that host is away the result is queued=true, delivered=false with a note: " +
				"it is kept and delivered once when a window is connected to it again, so do not resend it and do not act as if " +
				"it was read; now=true refuses instead; a secret in the text is removed before it is kept, " +
				"the recipient is shown that, and the result says redacted=true: have the recipient use bctl secret run instead). Reply with reply_to (to may then be omitted: it goes to the original " +
				"sender, on whatever host it is). Never type into another agent's prompt to talk to it: mailbox messages " +
				"reach a Claude Code agent through the beagleterm plugin's hooks. " +
				"Each recipient's result says delivered or why not, and for an agent that is idle a note of what happens now. A mailbox message to an agent whose turn is over " +
				"(now or later; a background job it left running does not count) makes the daemon type one line `[beagleterm] 1 unread message from … : read it with message_read` " +
				"into its terminal, once per batch; no_ping=true leaves the message unannounced. " +
				"when_ready=true (typed) has the session server hold the line until the target is next idle or needs-input " +
				"with no unsent text of the user's, then type it and confirm its Enter (pressed again while the agent's input " +
				"box still holds it): the result is delivered when that happened at once, or queued=true (reason \"queued\") " +
				"when it has to wait — it survives you disconnecting, and its outcome comes later as a message.typed event " +
				"and, unless it was typed, a note in your mailbox (timed-out, exited, draft-present, not-submitted, held, " +
				"user-held, ...). Every typed rule applies again at the moment it is typed.",
			InputSchema: schema(map[string]map[string]any{
				"to":              str("%N | processId | @N | * | a unique name. Omit only with reply_to."),
				"text":            str("The message. Typed messages are made single-line, control characters removed."),
				"mode":            map[string]any{"type": "string", "enum": []string{"mailbox", "typed"}, "description": "mailbox (default) or typed."},
				"reply_to":        str("The messageId you are answering; joins its thread."),
				"thread":          str("An explicit thread id."),
				"interrupt":       flag("typed only: type even while the target is working."),
				"force":           str("typed only: the holder id a refusal named, to type into a terminal another agent holds; or \"user\" to ask the user in the window."),
				"submit":          flag("typed only: press Enter after the text (default true)."),
				"when_ready":      flag("typed: hold it until the target is idle or needs-input, then type it, its Enter confirmed (cannot be combined with interrupt)."),
				"timeout_seconds": map[string]any{"type": "number", "description": "when_ready only: how long it may be held (default 1800, at most 86400)."},
				"no_ping":         flag("mailbox only: do not have the daemon tell an idle recipient agent it has mail."),
				"now":             flag("host/target only: refuse instead of keeping the message when that host is not connected."),
				"as":              asProp,
			}, "text"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				text, err := requireStr(a, "text")
				if err != nil {
					return "", err
				}
				params := withClaim(map[string]any{"text": text}, "from", strArg(a, "as"))
				if to := strArg(a, "to"); to != "" {
					params["to"] = to
				} else if strArg(a, "reply_to") == "" {
					return "", errors.New("to is required unless reply_to names the message you are answering")
				}
				for k, wire := range map[string]string{"reply_to": "replyTo", "thread": "thread", "mode": "mode", "force": "force"} {
					if v := strArg(a, k); v != "" {
						params[wire] = v
					}
				}
				if boolArg(a, "interrupt") {
					params["interrupt"] = true
				}
				if v, ok := a["submit"].(bool); ok && !v {
					params["submit"] = false
				}
				if boolArg(a, "now") {
					params["now"] = true
				}
				if boolArg(a, "no_ping") {
					params["noPing"] = true
				}
				if boolArg(a, "when_ready") {
					if boolArg(a, "interrupt") {
						return "", errors.New("when_ready waits for the target to be ready; interrupt types now: pick one")
					}
					params["mode"] = "typed"
					params["whenReady"] = true
					if secs := numArg(a, "timeout_seconds", 0); secs < 0 {
						return "", errors.New("timeout_seconds must be positive")
					} else if secs > 0 {
						params["timeoutMs"] = int64(secs * 1000)
					}
				} else if _, ok := a["timeout_seconds"]; ok {
					return "", errors.New("timeout_seconds is for when_ready")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					reply, err := sendMessage(c, params)
					if err != nil {
						return "", errors.New(msgRefusalText(err))
					}
					b, err := json.Marshal(reply)
					return string(b), err
				})
			},
		},
		{
			Name: "message_read",
			Description: "Read your mailbox, oldest first. By default the messages returned are removed once this answer was written (read once). " +
				"peek=true leaves them; call message_ack after acting on them, so a crash before then leaves them for " +
				"the next read. wait_seconds blocks until a message arrives (up to 600) — use it instead of polling.",
			InputSchema: schema(map[string]map[string]any{
				"wait_seconds": num("Wait this long for a message when the mailbox is empty (0-600)."),
				"peek":         flag("Leave the messages in the mailbox."),
				"max":          num("At most this many (1-100, default 50)."),
				"as":           asProp,
			}),
			handed: func(s *mcpServer, a map[string]any) (string, func(), error) {
				params := withClaim(map[string]any{"peek": boolArg(a, "peek")}, "as", strArg(a, "as"))
				if w := numArg(a, "wait_seconds", 0); w > 0 {
					params["waitMs"] = int(w * 1000)
				}
				if m := numArg(a, "max", 0); m > 0 {
					params["max"] = int(m)
				}
				return s.readMail(a, params)
			},
		},
		{
			Name: "message_deliver",
			Description: "Deliver one message to the agent running in a terminal, without typing into it: into that " +
				"terminal's mailbox, from where the beagleterm plugin's hooks hand it to a Claude Code agent at its next tool " +
				"round, prompt or stop. For tools that alert an agent (a browser error, an incident). to: a processId, an OS " +
				"pid (the agent's own, or its shell's), a name, \"self\" (your own terminal) or host/target. label names your " +
				"tool; it is shown to the agent as a claim, while the sending process is what your token proves. " +
				"Answers {messageId, status: queued | delivered | failed}; message_status says when it was read.",
			InputSchema: schema(map[string]map[string]any{
				"to":     str("processId | OS pid | name | self | host/target."),
				"text":   str("The message."),
				"label":  str("Your tool's name (agnt, ci, ...), shown as a claim."),
				"thread": str("An explicit thread id."),
			}, "to", "text"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				to, err := requireStr(a, "to")
				if err != nil {
					return "", err
				}
				text, err := requireStr(a, "text")
				if err != nil {
					return "", err
				}
				params := map[string]any{"to": deliverTarget(to), "text": text}
				for k, wire := range map[string]string{"label": "label", "thread": "thread"} {
					if v := strArg(a, k); v != "" {
						params[wire] = v
					}
				}
				return s.withClient(a, func(c *Client) (string, error) {
					reply, err := sendMessage(c, params)
					if err != nil {
						return "", errors.New(msgRefusalText(err))
					}
					status, d := deliverStatus(reply)
					b, err := json.Marshal(map[string]any{"messageId": reply.MessageID, "status": status, "to": d.Address, "results": reply.Results})
					return string(b), err
				})
			},
		},
		{
			Name: "message_status",
			Description: "What became of messages you sent: per message, queued (unread), read (and via: recv, ack, hook, " +
				"socket), dropped (its recipient exited with it unread) or unknown. " +
				"A message to another host is queued (with waitingFor, until a window carries it there), delivered, read, refused, " +
				"expired (given up after 90 days) or uncertain (it may or may not have arrived and was not sent again; ask the recipient).",
			InputSchema: schema(map[string]map[string]any{
				"ids": {"type": "array", "items": map[string]any{"type": "string"}, "description": "messageIds a send or deliver returned."},
			}, "ids"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				ids := strListArg(a, "ids")
				if len(ids) == 0 {
					return "", errors.New("pass ids")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("msg.status", map[string]any{"ids": ids})
					if err != nil {
						return "", errors.New(msgRefusalText(err))
					}
					return string(r), nil
				})
			},
		},
		{
			Name:        "message_ack",
			Description: "Remove messages you have handled from your mailbox (after message_read with peek=true). Pass ids, or all=true.",
			InputSchema: schema(map[string]map[string]any{
				"ids": {"type": "array", "items": map[string]any{"type": "string"}, "description": "messageIds to remove."},
				"all": flag("Remove every message, except an answer of the user's you were not shown yet."),
				"as":  asProp,
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := withClaim(map[string]any{}, "as", strArg(a, "as"))
				if ids := strListArg(a, "ids"); len(ids) > 0 {
					params["ids"] = ids
				} else if boolArg(a, "all") {
					params["all"] = true
				} else {
					return "", errors.New("pass ids or all=true")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("msg.ack", params)
					if err != nil {
						return "", errors.New(msgRefusalText(err))
					}
					return string(r), nil
				})
			},
		},
	}
}

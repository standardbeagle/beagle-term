package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"sync"
)

// `bctl mcp` is a Model Context Protocol server on stdio. An agent (Claude Code, Codex, Gemini,
// anything that speaks MCP) gets the terminals a session-server daemon owns as tools: list them, read
// their screens, type into them, wait for them to need input, start work that outlives the chat.
//
// It is the same surface as `bctl term` and `bctl op`, over the same daemon RPCs, so the
// daemon's ownership guard applies unchanged: a terminal another client holds refuses input until the
// caller names that holder (`force`). The server keeps no state; every tool call dials the daemon.

const mcpProtocolVersion = "2025-06-18"

var mcpSupportedVersions = map[string]bool{"2024-11-05": true, "2025-03-26": true, "2025-06-18": true}

// dialFunc opens a daemon connection for a host ("" is this machine's daemon).
type dialFunc func(host string) (*Client, error)

type mcpServer struct {
	dial dialFunc
	// getenv reads this terminal's environment for the Program Question endpoint (notice_post / notice_wait);
	// nil (tests) means the endpoint is never used.
	getenv func(string) string
	tools  []mcpTool
	index  map[string]*mcpTool

	// mail: what message_read already showed this agent (msg_mcp_read.go).
	mail seenMail

	outMu sync.Mutex
	out   io.Writer
	wg    sync.WaitGroup

	// calls: what to close when the agent gives up a call, by request id (mcpTool.waits).
	callsMu sync.Mutex
	calls   map[string]chan struct{}
}

type mcpTool struct {
	Name        string         `json:"name"`
	Description string         `json:"description"`
	InputSchema map[string]any `json:"inputSchema"`
	Annotations map[string]any `json:"annotations,omitempty"`
	handler     func(s *mcpServer, args map[string]any) (string, error)
	// content, when set, answers instead of handler with whole MCP content blocks — for a tool that
	// can return more than text (ui's window screenshot is an image block the agent can see).
	content func(s *mcpServer, args map[string]any) ([]map[string]any, error)
	// handed, when set, answers instead of handler and also returns what to do once the answer was written
	// to the agent (message_read's ack); nil for nothing.
	handed func(s *mcpServer, args map[string]any) (string, func(), error)
	// waits, when set, answers instead of handler, for a call that holds a question to the user open: gone is closed
	// when the agent cancels the call or leaves, and the question must go then.
	waits func(s *mcpServer, args map[string]any, gone <-chan struct{}) (string, error)
}

func cmdMCP(args []string) {
	if hasFlag(args, "--help") || hasFlag(args, "-h") {
		fmt.Fprintln(os.Stderr, "bctl mcp — MCP server on stdio exposing BeagleTerm's terminals as tools.\n"+
			"Register it with an agent, e.g.:  claude mcp add beagleterm -- bctl mcp\n"+
			"Tools take an optional host (wsl://… | ssh://…); BEAGLE_HOST sets the default.")
		return
	}
	dropUnfilledVars()
	noteStartExe() // which build this long-lived server is, so a later upgrade can be named (stale_binary.go)
	s := newMCPServer(func(host string) (*Client, error) {
		if host == "" {
			host = os.Getenv("BEAGLE_HOST")
		}
		return connectForOp(host)
	}, os.Stdout)
	s.getenv = os.Getenv
	s.serve(os.Stdin)
}

// dropUnfilledVars unsets a terminal variable that holds the agent's own placeholder (${env:NAME}): outside a BeagleTerm terminal
// some agents hand over the text of the entry (agent_clis.go) as it stands, which is no id, token or socket.
func dropUnfilledVars() {
	for _, n := range terminalVars {
		if v, set := os.LookupEnv(n); set && (v == "" || strings.HasPrefix(v, "${")) {
			_ = os.Unsetenv(n)
		}
	}
}

func newMCPServer(dial dialFunc, out io.Writer) *mcpServer {
	s := &mcpServer{dial: dial, out: out, index: map[string]*mcpTool{}}
	s.tools = mcpTools()
	for i := range s.tools {
		s.index[s.tools[i].Name] = &s.tools[i]
	}
	return s
}

// serve reads one JSON-RPC message per line until stdin closes, then waits for calls in flight.
func (s *mcpServer) serve(in io.Reader) {
	r := bufio.NewReaderSize(in, 1<<20)
	for {
		line, err := readBoundedLine(r)
		if errors.Is(err, errFrameTooLarge) {
			// The rest of that line is still to come and no frame can be found after it: say so, and stop.
			s.writeError(nil, -32600, fmt.Sprintf("request too large: a line over %d bytes", maxReplyBytes))
			break
		}
		if len(strings.TrimSpace(string(line))) > 0 {
			s.handleLine(line)
		}
		if err != nil {
			break
		}
	}
	s.callsMu.Lock()
	for id, gone := range s.calls {
		close(gone)
		delete(s.calls, id)
	}
	s.callsMu.Unlock()
	s.wg.Wait()
}

// begin returns what is closed when the agent gives this call up, and what to call at its end.
func (s *mcpServer) begin(id string) (<-chan struct{}, func()) {
	gone := make(chan struct{})
	s.callsMu.Lock()
	defer s.callsMu.Unlock()
	if s.calls == nil {
		s.calls = map[string]chan struct{}{}
	}
	s.calls[id] = gone
	return gone, func() {
		s.callsMu.Lock()
		defer s.callsMu.Unlock()
		if s.calls[id] == gone {
			delete(s.calls, id)
		}
	}
}

func (s *mcpServer) cancel(id string) {
	s.callsMu.Lock()
	defer s.callsMu.Unlock()
	if gone, ok := s.calls[id]; ok {
		close(gone)
		delete(s.calls, id)
	}
}

type rpcRequest struct {
	ID     json.RawMessage `json:"id"`
	Method string          `json:"method"`
	Params json.RawMessage `json:"params"`
}

// mcpInstructions is what every agent is told at connect, so it is paid on every connection: a compact
// map from situation to tool, preferring the window's questions, notices and panels over terminal text.
const mcpInstructions = "You run inside BeagleTerm; the user often is not watching your terminal. Pick the window surface, not terminal text: " +
	"a decision -> notice_post with question.options (one; recommended first, a one-line why) or interview_ask (several, one card each), " +
	"never a question left in your reply, whether \"shall I?\", \"which one?\" or a list of open questions (a card has buttons, is counted and reaches the phone; " +
	"prefer it to AskUserQuestion, which only this terminal shows); finished, blocked or needs-you -> notice_post (shows in the Inbox, on the phone, as attention); " +
	"a report, plan, table, test results, chart or progress -> surface_post / surface_update, note_pin, surface_ask to get it approved; " +
	"a report or design page you wrote as HTML -> html_file on notice_post, surface_post or interview_ask (shown in the panel with its " +
	"pictures and questions, on the phone too), never the viewer, a browser or a server of your own; " +
	"a running web app or OAuth flow -> ui {domain:\"browser\"} (ports forwarded); a source file or diff to look at -> ui {domain:\"editor\"} " +
	"(ui {domain:\"help\"} lists editors, viewers, panels, chats, dock); long work -> run_command, then events_watch (pass back lastId as " +
	"since_id) or operation_wait, checks_get for failures; another agent -> process_list, message_send (mailbox; never type into its " +
	"prompt), message_read with wait_seconds; a credential -> secret_list, run_command secrets; helpers -> terminal_split or tmux panes. " +
	"Title a question with the question itself (under ~80 characters), a one-sentence summary, a body of a few lines. " +
	"Terminals: terminal_list ids; drive one with terminal_send / terminal_key, terminal_wait after_change=true, terminal_read. " +
	"If a call is refused because another client holds a terminal, tell the user before retrying with force."

func (s *mcpServer) handleLine(line []byte) {
	var req rpcRequest
	if err := json.Unmarshal(line, &req); err != nil {
		s.writeError(nil, -32700, "parse error")
		return
	}
	isNotification := len(req.ID) == 0
	switch req.Method {
	case "initialize":
		var p struct {
			ProtocolVersion string `json:"protocolVersion"`
		}
		_ = json.Unmarshal(req.Params, &p)
		version := mcpProtocolVersion
		if mcpSupportedVersions[p.ProtocolVersion] {
			version = p.ProtocolVersion
		}
		s.writeResult(req.ID, map[string]any{
			"protocolVersion": version,
			"capabilities":    map[string]any{"tools": map[string]any{}},
			"serverInfo":      map[string]any{"name": "beagleterm", "version": version0()},
			"instructions":    mcpInstructions,
		})
	case "ping":
		s.writeResult(req.ID, map[string]any{})
	case "tools/list":
		s.writeResult(req.ID, map[string]any{"tools": s.tools})
	case "tools/call":
		s.wg.Add(1)
		gone, end := s.begin(string(req.ID))
		go func() {
			defer s.wg.Done()
			defer end()
			result, written := s.callToolThen(req.Params, gone)
			s.writeResult(req.ID, result)
			written()
		}()
	case "notifications/cancelled":
		var p struct {
			RequestID json.RawMessage `json:"requestId"`
		}
		if json.Unmarshal(req.Params, &p) == nil {
			s.cancel(string(p.RequestID))
		}
	default:
		if !isNotification {
			s.writeError(req.ID, -32601, "method not found: "+req.Method)
		}
	}
}

func version0() string { return version }

// callTool runs one tool and shapes the MCP result. A failing tool is a result with isError, not a
// JSON-RPC error: the protocol reserves those for malformed requests, and the model needs the message.
func (s *mcpServer) callTool(params json.RawMessage) map[string]any {
	result, written := s.callToolThen(params, nil)
	written()
	return result
}

// callToolThen is callTool with what is to happen once the result was written (mcpTool.handed); never nil.
func (s *mcpServer) callToolThen(params json.RawMessage, gone <-chan struct{}) (map[string]any, func()) {
	then := func() {}
	result := s.runTool(params, &then, gone)
	return result, then
}

func (s *mcpServer) runTool(params json.RawMessage, then *func(), gone <-chan struct{}) map[string]any {
	var p struct {
		Name      string         `json:"name"`
		Arguments map[string]any `json:"arguments"`
	}
	if err := json.Unmarshal(params, &p); err != nil {
		return toolError("invalid tools/call params")
	}
	t, ok := s.index[p.Name]
	if !ok {
		return toolError("unknown tool " + p.Name)
	}
	if p.Arguments == nil {
		p.Arguments = map[string]any{}
	}
	if err := checkTargetArguments(p.Arguments); err != nil {
		return toolError(err.Error())
	}
	if t.content != nil {
		blocks, err := t.content(s, p.Arguments)
		if err != nil {
			return toolError(describeErr(err))
		}
		return map[string]any{"content": blocks}
	}
	var text string
	var err error
	if t.waits != nil {
		text, err = t.waits(s, p.Arguments, gone)
	} else if t.handed != nil {
		var written func()
		if text, written, err = t.handed(s, p.Arguments); written != nil {
			*then = written
		}
	} else {
		text, err = t.handler(s, p.Arguments)
	}
	if err != nil {
		return toolError(describeErr(err))
	}
	return map[string]any{"content": []map[string]any{{"type": "text", "text": text}}}
}

func toolError(msg string) map[string]any {
	return map[string]any{"isError": true, "content": []map[string]any{{"type": "text", "text": msg}}}
}

// describeErr turns a daemon error into something an agent can act on.
func describeErr(err error) string {
	text, code := refusalText(err, "", func(holder string) string { return fmt.Sprintf("repeat the call with force=%q", holder) })
	if code == exitNotFound {
		text += " (it may have exited; use terminal_list to see what is running)"
	}
	return text
}

func (s *mcpServer) write(v any) error {
	data, err := json.Marshal(v)
	if err != nil {
		return err
	}
	s.outMu.Lock()
	defer s.outMu.Unlock()
	_, err = s.out.Write(append(data, '\n'))
	return err
}

func (s *mcpServer) writeResult(id json.RawMessage, result any) {
	if len(id) == 0 {
		return
	}
	if err := s.write(map[string]any{"jsonrpc": "2.0", "id": id, "result": result}); err != nil {
		var unenc *json.UnsupportedValueError
		var unsup *json.UnsupportedTypeError
		var marsh *json.MarshalerError
		if errors.As(err, &unenc) || errors.As(err, &unsup) || errors.As(err, &marsh) {
			// The agent is waiting on this id: an answer it cannot get must still be an answer.
			s.writeError(id, -32603, "the result could not be encoded as JSON: "+err.Error())
		}
	}
}

func (s *mcpServer) writeError(id json.RawMessage, code int, msg string) {
	if len(id) == 0 {
		id = json.RawMessage("null")
	}
	_ = s.write(map[string]any{"jsonrpc": "2.0", "id": id, "error": map[string]any{"code": code, "message": msg}})
}

// pqEnv is the environment to reach this terminal's Program Question endpoint with, or nil when the call names
// another host (whose daemon is not the one that issued this terminal's token) or none is configured.
func (s *mcpServer) pqEnv(args map[string]any) func(string) string {
	if s.getenv == nil || strArg(args, "host") != "" {
		return nil
	}
	if s.getenv("BEAGLE_HOST") != "" {
		return nil
	}
	return s.getenv
}

// withClient dials the host named in args, runs fn, and closes the connection.
func (s *mcpServer) withClient(args map[string]any, fn func(c *Client) (string, error)) (string, error) {
	c, err := s.dial(strArg(args, "host"))
	if err != nil {
		return "", err
	}
	defer c.Close()
	return fn(c)
}

func strArg(a map[string]any, k string) string { v, _ := a[k].(string); return v }
func boolArg(a map[string]any, k string) bool  { v, _ := a[k].(bool); return v }
func numArg(a map[string]any, k string, def float64) float64 {
	if v, ok := a[k].(float64); ok {
		return v
	}
	return def
}
func strListArg(a map[string]any, k string) []string {
	var out []string
	if l, ok := a[k].([]any); ok {
		for _, e := range l {
			if s, ok := e.(string); ok {
				out = append(out, s)
			}
		}
	}
	return out
}

func requireStr(a map[string]any, k string) (string, error) {
	v := strArg(a, k)
	if v == "" {
		return "", fmt.Errorf("%s is required", k)
	}
	return v, nil
}

// schema builds a JSON-schema object. props maps a name to {type, description}; required lists names.
func schema(props map[string]map[string]any, required ...string) map[string]any {
	p := map[string]any{"host": map[string]any{"type": "string",
		"description": "Where the daemon runs: wsl://[Distro] or ssh://[user@]host[:port]. Omit for this machine."}}
	for k, v := range props {
		p[k] = v
	}
	s := map[string]any{"type": "object", "properties": p}
	if len(required) > 0 {
		s["required"] = required
	}
	return s
}

func str(desc string) map[string]any  { return map[string]any{"type": "string", "description": desc} }
func flag(desc string) map[string]any { return map[string]any{"type": "boolean", "description": desc} }
func num(desc string) map[string]any  { return map[string]any{"type": "number", "description": desc} }

var readOnly = map[string]any{"readOnlyHint": true}
var destructive = map[string]any{"destructiveHint": true}

// toTheUser marks a tool that only shows the user something or asks them: it changes nothing else and reaches nobody else. Said
// because an agent takes a tool that says nothing for one that may do both, and Codex then refuses the question, or asks the
// user whether it may ask them.
var toTheUser = map[string]any{"readOnlyHint": false, "destructiveHint": false, "openWorldHint": false}

func mcpTools() []mcpTool {
	return append(append(append(append(append(append(baseMCPTools(), noticeMCPTools()...), append(backlogMCPTools(), branchesMCPTools()...)...), shutdownMCPTools()...), append(append(procsMCPTools(), containersMCPTools()...), append(cleanupMCPTools(), conversationMCPTools()...)...)...), append(append(append(provenanceMCPTools(), proofMCPTools()...), serviceMCPTools()...), formatsMCPTool())...), append(append(append(statusMCPTools(), serveMCPTools()...), append(append(actionMCPTools(), historyMCPTools()...), append(append(projectMCPTools(), machinesMCPTools()...), accountsMCPTools()...)...)...), capabilitiesMCPTool())...)
}

func baseMCPTools() []mcpTool {
	return append(append(append(append(append(append(terminalMCPTools(), termWatchMCPTool()), guiMCPTools()...), messagingMCPTools()...),
		surfaceMCPTools()...), append(desktopMCPTools(), interviewMCPTools()...)...), append(append(append(eventsMCPTools(), fleetMCPTools()...), checkMCPTools()...), uiMCPTool(), httpMCPTool(), activityMCPTool())...)
}

func terminalMCPTools() []mcpTool {
	idProp := map[string]map[string]any{"id": str("processId from terminal_list")}
	forceProp := str("Another agent's client id, only to override a refusal that named it; or \"user\" to ask the user " +
		"to allow it in the window when their window holds the terminal (only after the user agreed).")
	return []mcpTool{
		{
			Name:        "terminal_list",
			Description: "List the live terminals on the daemon and what each is doing: needs-input (blocked on the user), working, idle. Use needs_input to see only what is blocked.",
			InputSchema: schema(map[string]map[string]any{"needs_input": flag("Only terminals waiting on the user.")}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("process.listActivity", map[string]any{"needsInput": boolArg(a, "needs_input")})
					return string(r), err
				})
			},
		},
		{
			Name:        "terminal_read",
			Description: "Read a terminal's visible screen as plain text (what a person looking at it would see). Works for full-screen programs.",
			InputSchema: schema(idProp, "id"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("process.preview", map[string]any{"processIds": []string{id}})
					if err != nil {
						return "", err
					}
					text, ok := screenText(r, id)
					if !ok {
						return "", fmt.Errorf("no screen for %s (unknown, exited, or it draws nothing)", id)
					}
					return text, nil
				})
			},
		},
		{
			Name: "terminal_send",
			Description: "Type text into a terminal. No newline is added unless enter is true. Prefer this for answering prompts " +
				"and sending commands to a program that is already running. To talk to another agent use message_send instead: typing lands in its prompt.",
			InputSchema: schema(map[string]map[string]any{
				"id": idProp["id"], "text": str("Text to type."), "enter": flag("Press Enter after the text."), "force": forceProp,
			}, "id", "text"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				text := strArg(a, "text")
				if boolArg(a, "enter") {
					text += "\r"
				}
				if text == "" {
					return "", errors.New("text is required")
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := sendInput(c, id, text, strArg(a, "force"))
					if err != nil {
						return "", err
					}
					return "sent " + fmt.Sprint(len(text)) + " bytes " + string(r), nil
				})
			},
		},
		{
			Name:        "terminal_key",
			Description: "Press named keys in a terminal: enter, esc, tab, space, backspace, delete, up, down, left, right, home, end, pgup, pgdn, ctrl-<letter> (ctrl-c interrupts).",
			InputSchema: map[string]any{"type": "object", "required": []string{"id", "keys"}, "properties": map[string]any{
				"host": schema(nil)["properties"].(map[string]any)["host"],
				"id":   idProp["id"], "force": forceProp,
				"keys": map[string]any{"type": "array", "items": map[string]any{"type": "string"}, "description": "Keys in order."},
			}},
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				keys := strListArg(a, "keys")
				if len(keys) == 0 {
					return "", errors.New("keys is required")
				}
				var data strings.Builder
				for _, k := range keys {
					b, ok := keyData(k)
					if !ok {
						return "", fmt.Errorf("unknown key %q", k)
					}
					data.WriteString(b)
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := sendInput(c, id, data.String(), strArg(a, "force"))
					if err != nil {
						return "", err
					}
					if note := droppedKeysNote(r); note != "" {
						return "pressed " + strings.Join(keys, " ") + ", but " + note, nil
					}
					return "pressed " + strings.Join(keys, " "), nil
				})
			},
		},
		{
			Name: "terminal_wait",
			Description: "Block until a terminal reaches a state: needs-input, working, idle, or exited. Returns the terminal's row, or " +
				"timed_out. Set after_change=true right after sending input, so an idle terminal that has not started working yet does not satisfy 'idle'.",
			InputSchema: schema(map[string]map[string]any{
				"id": idProp["id"], "until": str("needs-input | working | idle | exited"),
				"timeout_seconds": num("Give up after this long (default 60, at most 600)."),
				"after_change":    flag("Only count the state once it has changed since this wait began, however briefly."),
			}, "id", "until"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				until, err := requireStr(a, "until")
				if err != nil {
					return "", err
				}
				timeout := numArg(a, "timeout_seconds", 60)
				if timeout < 0 || timeout > 600 {
					timeout = 600
				}
				return s.withClient(a, func(c *Client) (string, error) {
					row, code, err := termWait(c, id, until, timeout, boolArg(a, "after_change"))
					if err != nil {
						return "", err
					}
					switch code {
					case 0:
						if row == nil {
							return `{"state":"exited"}`, nil
						}
						b, _ := json.Marshal(row)
						return string(b), nil
					case exitTimedOut:
						b, _ := json.Marshal(row)
						return fmt.Sprintf(`{"timed_out":true,"after_seconds":%v,"current":%s}`, timeout, b), nil
					}
					return "", fmt.Errorf("wait ended with status %d", code)
				})
			},
		},
		{
			Name:        "terminal_kill",
			Description: "End a terminal and its process. This cannot be undone.",
			InputSchema: schema(map[string]map[string]any{"id": idProp["id"], "force": forceProp}, "id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				return s.withClient(a, func(c *Client) (string, error) {
					params := map[string]any{"processId": id}
					if f := strArg(a, "force"); f != "" {
						params["force"] = f
					}
					r, err := c.Call("process.kill", params)
					return string(r), err
				})
			},
		},
		{
			Name: "terminal_rename",
			Description: "Name a terminal: the name the window's tab, the Inbox, the phone and terminal_list all show. Kept by the terminal's daemon, " +
				"so it needs no window and survives a reload or restart. You may name your own terminal and those related to it; another is named through the user's window.",
			InputSchema: schema(map[string]map[string]any{"id": idProp["id"], "name": str("The new name.")}, "id", "name"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				id, err := requireStr(a, "id")
				if err != nil {
					return "", err
				}
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				var fellBack bool
				out, err := s.withClient(a, func(c *Client) (string, error) {
					r, fb, err := renameOnDaemon(c, id, name)
					fellBack = fb
					return string(r), err
				})
				if err != nil || !fellBack {
					return out, err
				}
				p, err := windowCommandPayload("rename", []string{id, name})
				if err != nil {
					return "", err
				}
				return guiCall("send", map[string]any{"type": "window:command", "data": p})
			},
		},
		{
			Name: "terminal_split",
			Description: "Show a terminal beside the foreground one in the running BeagleTerm window, or close the split with off=true. Needs the window open. " +
				"With template: start that agent template (templates_list) in a new pane beside your own terminal instead, task being its assignment; returns the new pane and processId. " +
				"Use it to spawn a helper agent the user can watch, rather than a hidden background process.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{
				"id": idProp["id"], "off": map[string]any{"type": "boolean", "description": "Close the split instead."},
				"template": str("An agent template's name: start it in a new pane beside yours (id and off are then ignored)."),
				"task":     str("With template: the assignment, passed to the agent as one argument."),
				"name":     str("With template: the new terminal's name (default <template prefix>-<n>)."),
				"cwd":      str("With template: working directory (absolute)."),
				"down":     flag("With template: stack the pane below yours instead of beside it.")}},
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				if tpl := strArg(a, "template"); tpl != "" {
					p, err := templateSplitParams(os.Getenv("TMUX_PANE"), tpl, strArg(a, "task"), strArg(a, "name"), strArg(a, "cwd"), boolArg(a, "down"))
					if err != nil {
						return "", err
					}
					// The pane lives on the daemon this agent runs under: never a host argument.
					return s.withClient(map[string]any{}, func(c *Client) (string, error) {
						r, err := c.Call("pane.split", p)
						return string(r), templateErrorOrNil(err)
					})
				}
				args := []string{}
				if off, _ := a["off"].(bool); off {
					args = append(args, "--off")
				}
				if id := strArg(a, "id"); id != "" {
					args = append(args, id)
				}
				p, err := windowCommandPayload("split", args)
				if err != nil {
					return "", err
				}
				return guiCall("send", map[string]any{"type": "window:command", "data": p})
			},
		},
		{
			Name: "run_command",
			Description: "Start a command in the daemon. It keeps running if this chat or the BeagleTerm window closes. Returns an operation id; " +
				"with wait=true, blocks (up to timeout_seconds) and returns the result with the exit code and output tail. " +
				"Give command, or template (an agent template from templates_list) plus task to start a specialist agent. " +
				"Use it instead of a background shell for builds, tests and servers: it outlives you, its results reach the window's Checks panel, and events_watch tells you when it ends. " +
				"If the session server stops while it runs, it stays ended (state cut-off) and is not run again unless you set rerun.",
			InputSchema: map[string]any{"type": "object", "properties": map[string]any{
				"host":            schema(nil)["properties"].(map[string]any)["host"],
				"command":         map[string]any{"type": "array", "items": map[string]any{"type": "string"}, "description": "Program and arguments, e.g. [\"make\",\"test\"]. Not a shell line. On a WSL host, [\"windows:pwsh\"] is a Windows shell there (shells_list)."},
				"template":        str("Instead of command: an agent template's name (templates_list). The host's daemon fills in its program and role."),
				"task":            str("With template: the agent's assignment, passed as one argument."),
				"name":            str("The terminal's name (with template, default <template prefix>-<n>)."),
				"cwd":             str("Working directory (absolute on the host that runs it)."),
				"wait":            flag("Wait for it to finish."),
				"timeout_seconds": num("With wait: give up after this long (default 120, at most 600)."),
				"secrets": map[string]any{"type": "array", "items": map[string]any{"type": "string"},
					"description": "Names of keys the user stored in BeagleTerm (Settings > Secrets) to set in the command's environment, e.g. [\"OPENAI_API_KEY\"]. " +
						"Resolved by the host's session server; you never see the value. secret_list says which are held. Never ask the user for a key."},
				"tags": map[string]any{"type": "array", "items": map[string]any{"type": "string"},
					"description": "Labels for events_watch's tag: selector, e.g. [\"team:refactor\"]."},
				"keep": map[string]any{"type": "array", "items": map[string]any{"type": "string"},
					"description": "Files to keep with its result however it ends, unless it is cancelled, e.g. [\"out/report.html\", \"*.png\"]: paths below cwd or its own temporary folder (TMPDIR), * and ? in the last part only. " +
						"What it leaves in that folder otherwise is removed when it ends; when it fails, its logs, test reports and crash files are kept too. At most 10 MB."},
				"remove": map[string]any{"type": "array", "items": map[string]any{"type": "string"},
					"description": "What it writes outside its own temporary folder and nobody needs after it, removed when it ends. Below cwd or the temporary folder, and not there before it starts."},
				"report_to": str("Parent terminal (process id, %N pane, or \"self\") mailed when the command needs input (proven parent) or exits."),
				"end_with_parent": flag("End the command when its parent terminal (report_to, else yours) exits, is killed or is swept. " +
					"Default: it outlives you. Refused when the daemon cannot prove the parent or it is already gone."),
				"long_lived": flag("It never ends (a watcher, a feed, a local server): booked as a tman service at a floor of nearly " +
					"nothing instead of holding a core of the queue. Leave it off for builds and tests. To have it started again after a crash or a reboot: service_add."),
				"rerun": flag("Run it again by itself, from the start, if the session server stops while it runs. Set it only for something meant to " +
					"keep running (a watcher, a local server) or safe to run twice. Never for a push, publish, deploy or merge: the session server refuses to repeat those."),
			}},
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				command := strListArg(a, "command")
				template := strArg(a, "template")
				if len(command) == 0 && template == "" {
					return "", errors.New("command (or template) is required")
				}
				if len(command) > 0 && template != "" {
					return "", errors.New("give command or template, not both")
				}
				cwd := strArg(a, "cwd")
				if cwd != "" && strArg(a, "host") == "" && os.Getenv("BEAGLE_HOST") == "" {
					abs, err := filepath.Abs(cwd)
					if err != nil {
						return "", err
					}
					cwd = abs
				}
				return s.withClient(a, func(c *Client) (string, error) {
					opID, procID, err := startSpawn(c, spawnSpec{cwd: cwd, command: command, template: template,
						task: strArg(a, "task"), title: strArg(a, "name"), env: byAgent(reportEnv(strArg(a, "report_to")), true),
						endWithParent: boolArg(a, "end_with_parent"), longLived: boolArg(a, "long_lived"),
						rerun: boolArg(a, "rerun"), tags: strListArg(a, "tags"), secrets: strListArg(a, "secrets"),
						keep: strListArg(a, "keep"), remove: strListArg(a, "remove")})
					if err != nil {
						return "", templateErrorOrNil(err)
					}
					if !boolArg(a, "wait") {
						return fmt.Sprintf(`{"operationId":%q,"processId":%q}`, opID, procID), nil
					}
					timeout := numArg(a, "timeout_seconds", 120)
					if timeout < 0 || timeout > 600 {
						timeout = 600
					}
					r, err := waitOperation(c, func() (*Client, error) { return s.dial(strArg(a, "host")) },
						map[string]any{"operationId": opID, "timeoutMs": int(timeout * 1000)})
					return string(r), err
				})
			},
		},
		{
			Name: "shells_list",
			Description: "The Windows shells a WSL host can open: PowerShell 7, Windows PowerShell 5.1, Command Prompt, with the computer's name, or why one is unavailable. " +
				"Start one with run_command, its command name being the command (e.g. [\"windows:pwsh\"]). Empty on a host that is not WSL.",
			InputSchema: schema(nil),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("shell.list", map[string]any{})
					return string(r), shellsError(err)
				})
			},
		},
		{
			Name: "templates_list",
			Description: "The agent templates on a host: name, description, command, role (abridged). Start one with run_command or terminal_split " +
				"{template, task}. Files the daemon could not use are listed under problems with the reason.",
			InputSchema: schema(nil),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("template.list", map[string]any{})
					return string(r), templateErrorOrNil(err)
				})
			},
		},
		{
			Name: "secret_list",
			Description: "The keys the user stored in BeagleTerm (Settings > Secrets) that this host holds: name, aliases (it is set as its name and every alias), delivery, expiry, and any variable two held secrets both set (set as neither). " +
				"Never values. Pass names to run_command's secrets to run a command with them; never ask the user to paste a key.",
			InputSchema: schema(nil),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("secret.status", map[string]any{})
					return string(r), err
				})
			},
		},
		{
			Name:        "operation_get",
			Description: "Read an operation started by run_command: state, exit code, output tail, and under job how it ended and the files kept of it. " + cutOffHelp,
			InputSchema: schema(map[string]map[string]any{"id": str("operationId from run_command")}, "id"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return opCall(s, a, "operation.get", nil)
			},
		},
		{
			Name:        "operation_wait",
			Description: "Block until an operation ends (or timeout_seconds passes, default 120, at most 600). The reply says done:false when it is still running. " + cutOffHelp,
			InputSchema: schema(map[string]map[string]any{"id": str("operationId from run_command"), "timeout_seconds": num("Give up after this long.")}, "id"),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				t := numArg(a, "timeout_seconds", 120)
				if t < 0 || t > 600 {
					t = 600
				}
				return opCall(s, a, "operation.wait", map[string]any{"timeoutMs": int(t * 1000)})
			},
		},
		{
			Name:        "operation_cancel",
			Description: "Stop a running operation.",
			InputSchema: schema(map[string]map[string]any{"id": str("operationId from run_command"), "force": forceProp}, "id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				extra := map[string]any{}
				if f := strArg(a, "force"); f != "" {
					extra["force"] = f
				}
				return opCall(s, a, "operation.cancel", extra)
			},
		},
		{
			Name:        "operation_repaired",
			Description: "Say that what made an operation fail is repaired, or that nobody needs its output any more: the files kept of it are removed. Until then they stay.",
			InputSchema: schema(map[string]map[string]any{"id": str("operationId from run_command")}, "id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return opCall(s, a, "operation.repaired", nil)
			},
		},
	}
}

// cutOffHelp tells an agent what the cut-off state means, so it neither reports a failure nor waits for a re-run.
const cutOffHelp = "State cut-off: the session server stopped while it ran and it was not run again. That is not a failure of the command, " +
	"and its result is not known; note says how to start it again. Check what it already did first if running it twice could do harm."

func opCall(s *mcpServer, a map[string]any, method string, extra map[string]any) (string, error) {
	id, err := requireStr(a, "id")
	if err != nil {
		return "", err
	}
	params := map[string]any{"operationId": id}
	for k, v := range extra {
		params[k] = v
	}
	return s.withClient(a, func(c *Client) (string, error) {
		var r json.RawMessage
		var err error
		if method == "operation.wait" {
			// A server replace mid-wait: follow it to the next daemon, which answers for this id (op_wait.go).
			r, err = waitOperation(c, func() (*Client, error) { return s.dial(strArg(a, "host")) }, params)
		} else {
			r, err = c.Call(method, params)
		}
		return string(r), err
	})
}

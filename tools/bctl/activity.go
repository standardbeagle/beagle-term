package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// cmdActivity implements `bctl activity list|report`.
//
//	list   [--needs-input] [--host URI]   every live process on the daemon with what it is doing
//	report [--state S] [--evidence T] [--status T] [--progress N] [--notify T [--notify-title T]] [--process ID]
//	       [--badge KEY=VALUE]... [--badge-action KEY=ACTION]... [--clear-badge KEY]... [--clear-badges]
//	                                      an agent's own hook saying what it is doing, and its status badges
//	hook <event>                          Claude Code's lifecycle hooks (session-start, session-end,
//	                                      user-prompt-submit, pre-tool-use, post-tool-use, post-tool-use-failure,
//	                                      permission-request, notification, subagent-start, subagent-stop, stop,
//	                                      stop-failure, interrupt):
//	                                      reads the hook's JSON on stdin and reports where the turn is — the
//	                                      daemon holds it until the next hook — plus, for stop, the background
//	                                      work still running behind the turn. For permission-request on a Bash command it
//	                                      also answers Claude, when this host's command approval has an answer
//
// `report` is for hooks (Claude Code's Notification and Stop, say). The daemon puts the process's own
// id in BEAGLE_PROCESS_ID, so a hook needs no arguments beyond the state.
func cmdActivity(args []string) {
	if len(args) == 0 {
		fatal("activity requires a subcommand\nUsage: bctl activity list [--needs-input] [--host URI] | status <idle|working|done|blocked|error|clear> [--id ID] [--kind K] [--progress N] [--app A] [--title T] [--msg M] | report --state needs-input|working|idle [--evidence TEXT] [--badge KEY=VALUE [--badge-action KEY=ACTION]] [--clear-badge KEY | --clear-badges] [--process ID]")
	}
	sub, rest := args[0], args[1:]
	if sub == "status" {
		// In-band, to the terminal itself (OSC 7501): no daemon connection, so it works on any host.
		os.Exit(cmdProgramStatus(rest, os.Stdout, os.Stderr, openDevTTY))
	}
	if sub == "hook" {
		// A hook must never fail the agent's turn: whatever happens, it exits 0.
		os.Exit(activityHook(rest, os.Stdin, os.Stdout, os.Stderr, func() (hookCaller, error) { return ConnectDaemon() }))
	}
	host, rest := takeHostFlag(rest)
	remaining, pretty, _ := parseFlagsAndArgs(rest)

	switch sub {
	case "list":
		call := func(c *Client) (json.RawMessage, error) {
			return c.Call("process.listActivity", map[string]any{"needsInput": hasFlag(rest, "--needs-input")})
		}
		runActivityCall(host, call, pretty)

	case "report":
		state := flagValue(remaining, "--state")
		process := flagValue(remaining, "--process")
		if process == "" {
			process = os.Getenv("BEAGLE_PROCESS_ID")
		}
		status := flagValue(remaining, "--status")
		progress := flagValue(remaining, "--progress")
		notifyTitle := flagValue(remaining, "--notify-title")
		notifyBody := flagValue(remaining, "--notify")
		badges, clearBadges, berr := badgeParams(remaining)
		if berr != nil {
			fatal(berr.Error())
		}
		if state == "" && status == "" && progress == "" && notifyTitle == "" && notifyBody == "" && badges == nil && clearBadges == nil {
			fatal("activity report needs something to say: --state needs-input|working|idle, --status TEXT, --progress 0-100|clear|indeterminate, --notify TEXT [--notify-title T], --badge KEY=VALUE, --clear-badge KEY or --clear-badges")
		}
		if process == "" {
			fatal("activity report needs a process: pass --process, or run it inside a terminal BeagleTerm started (BEAGLE_PROCESS_ID)")
		}
		params := map[string]any{"processId": process}
		if state != "" {
			params["state"] = state
		}
		if ev := flagValue(remaining, "--evidence"); ev != "" {
			params["evidence"] = ev
		}
		if status != "" {
			params["status"] = status
		}
		switch progress {
		case "":
		case "clear", "indeterminate":
			params["progressState"] = progress
		default:
			pct, err := strconv.Atoi(progress)
			if err != nil || pct < 0 || pct > 100 {
				fatal("--progress must be 0-100, clear or indeterminate")
			}
			params["progressState"] = "normal"
			params["progress"] = pct
		}
		if notifyTitle != "" || notifyBody != "" {
			params["notify"] = map[string]any{"title": notifyTitle, "body": notifyBody}
		}
		if badges != nil {
			params["badges"] = badges
		}
		if clearBadges != nil {
			params["clearBadges"] = clearBadges
		}
		parent := os.Getenv(reportToEnv)
		runActivityCall(host, func(c *Client) (json.RawMessage, error) {
			res, err := c.Call("process.reportActivity", params)
			if err == nil && parent != "" && parent != process {
				if line := linkLine(state, flagValue(remaining, "--evidence"), process); line != "" {
					if lerr := tellParent(c, parent, line); lerr != nil {
						// The hook's own report landed; a parent that is gone must not fail it.
						fmt.Fprintf(os.Stderr, "bctl: could not tell the parent terminal: %v\n", lerr)
					}
				}
			}
			return res, err
		}, pretty)

	default:
		fatal(fmt.Sprintf("unknown activity subcommand %q", sub))
	}
}

func runActivityCall(host string, call func(*Client) (json.RawMessage, error), pretty bool) {
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	result, err := call(client)
	if err != nil {
		fatal(err.Error())
	}
	outputJSON(result, pretty)
}

// flagValues reads every `--name value` / `--name=value`, in order; nil when absent.
func flagValues(args []string, name string) []string {
	var out []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		if a == name && i+1 < len(args) {
			out = append(out, args[i+1])
			i++
		} else if strings.HasPrefix(a, name+"=") {
			out = append(out, strings.TrimPrefix(a, name+"="))
		}
	}
	return out
}

// splitBadge splits KEY=VALUE at the first '='. The key must be non-empty; the daemon owns the rest
// of the rules (ProcessBadges: identifier keys, bounded and sanitized values, four per terminal).
func splitBadge(flag, kv string) (string, string, error) {
	k, v, ok := strings.Cut(kv, "=")
	if !ok || k == "" {
		return "", "", fmt.Errorf("%s takes KEY=VALUE, got %q", flag, kv)
	}
	return k, v, nil
}

// badgeParams reads `--badge KEY=VALUE`, `--badge-action KEY=ACTION`, `--clear-badge KEY` and
// `--clear-badges` into process.reportActivity's `badges` ([{key, value, action?}], in order) and
// `clearBadges` ([key…], or true for all). Both nil when none was given. An action names a badge the
// same command sets: a badge's action is part of the badge, never a separate record.
func badgeParams(args []string) ([]map[string]any, any, error) {
	var badges []map[string]any
	index := map[string]int{}
	for _, kv := range flagValues(args, "--badge") {
		k, v, err := splitBadge("--badge", kv)
		if err != nil {
			return nil, nil, err
		}
		if v == "" {
			return nil, nil, fmt.Errorf("--badge %s= has no value: use --clear-badge %s to remove it", k, k)
		}
		if i, seen := index[k]; seen {
			badges[i]["value"] = v
			continue
		}
		index[k] = len(badges)
		badges = append(badges, map[string]any{"key": k, "value": v})
	}
	for _, kv := range flagValues(args, "--badge-action") {
		k, action, err := splitBadge("--badge-action", kv)
		if err != nil {
			return nil, nil, err
		}
		i, seen := index[k]
		if !seen {
			return nil, nil, fmt.Errorf("--badge-action %s: no --badge %s=VALUE in this command (an action belongs to a badge)", k, k)
		}
		if action != "" {
			badges[i]["action"] = action
		}
	}
	var clear any
	if hasFlag(args, "--clear-badges") {
		clear = true
	} else if keys := flagValues(args, "--clear-badge"); len(keys) > 0 {
		clear = keys
	}
	return badges, clear, nil
}

// flagValue reads `--name value` or `--name=value`; "" when absent.
func flagValue(args []string, name string) string {
	for i, a := range args {
		if a == name && i+1 < len(args) {
			return args[i+1]
		}
		if strings.HasPrefix(a, name+"=") {
			return strings.TrimPrefix(a, name+"=")
		}
	}
	return ""
}

// hookCaller is the part of *Client the activity hook uses, so a test can stand in for the daemon.
type hookCaller interface {
	Call(method string, params any) (json.RawMessage, error)
	Close() error
}

// backgroundTask is one entry of Claude Code's Stop / SubagentStop `background_tasks`.
type backgroundTask struct {
	ID          string `json:"id"`
	Type        string `json:"type"`
	Status      string `json:"status"`
	Description string `json:"description"`
	Name        string `json:"name"`
	AgentType   string `json:"agent_type"`
}

// maxHookTasks bounds what one report carries; the daemon bounds it again.
const maxHookTasks = 256

// maxPastStatuses bounds the statuses named past maxHookTasks: Claude Code has fewer than ten.
const maxPastStatuses = 32

// backgroundReportParams reads a Stop / SubagentStop hook's stdin and returns the
// process.reportActivity params that say what still runs behind the turn. ok is false when the
// payload carries no `background_tasks` at all (a Claude Code too old to say): then nothing is
// reported, and the daemon keeps reading the agent's footer. An empty list IS a report — "nothing
// is running" — and is sent. The daemon decides what counts as running; the CLI only relays.
func backgroundReportParams(processID string, in io.Reader) (map[string]any, bool) {
	var h struct {
		BackgroundTasks *[]backgroundTask  `json:"background_tasks"`
		SessionCrons    *[]json.RawMessage `json:"session_crons"`
	}
	if err := json.NewDecoder(io.LimitReader(in, 4<<20)).Decode(&h); err != nil || h.BackgroundTasks == nil {
		return nil, false
	}
	tasks := make([]map[string]any, 0, len(*h.BackgroundTasks))
	past := map[string]bool{}
	for i, t := range *h.BackgroundTasks {
		if i >= maxHookTasks {
			// Past the bound only the statuses are sent, each once: whether anything there still runs.
			if status := clipCell(t.Status, 64); !past[status] && len(past) < maxPastStatuses {
				past[status] = true
				tasks = append(tasks, map[string]any{"type": "other", "status": status})
			}
			continue
		}
		task := map[string]any{"type": clipCell(t.Type, 64), "status": clipCell(t.Status, 64)}
		// The task's id is what closes the status record the agent opened for it once it has ended
		// (ProgramStatusSet.CloseEndedTasks); only an id the protocol could have named a record by is sent.
		if len(t.ID) <= 128 && programStatusIDRe.MatchString(t.ID) {
			task["id"] = t.ID
		}
		if d := firstNonEmpty(t.Description, t.Name); d != "" {
			task["description"] = clipCell(d, 200)
		}
		if t.AgentType != "" {
			task["agentType"] = clipCell(t.AgentType, 64)
		}
		tasks = append(tasks, task)
	}
	background := map[string]any{"tasks": tasks}
	// The wake-ups the agent scheduled for itself (/loop, ScheduleWakeup, CronCreate): only how many, never their
	// prompts. A Claude Code that does not say leaves it out, which the daemon reads as "not told", never as none.
	if h.SessionCrons != nil {
		background["wakeups"] = len(*h.SessionCrons)
	}
	return map[string]any{"processId": processID, "background": background}, true
}

// addClosingWords adds the end of the turn's closing message to a main Stop's background report: the daemon decides
// from it whether the turn ended on a question to the user (one rule, TextQuestion), and keeps none of it. An empty
// message is an answer too; a hook that does not carry the field says nothing.
func addClosingWords(background map[string]any, raw []byte) {
	var h struct {
		LastMessage *string `json:"last_assistant_message"`
	}
	if json.Unmarshal(raw, &h) != nil || h.LastMessage == nil {
		return
	}
	background["said"] = closingTail(*h.LastMessage)
}

// hookEvents maps `bctl activity hook <event>` to the Claude Code hook it is installed under.
var hookEvents = map[string]string{
	"session-start":         "SessionStart",
	"session-end":           "SessionEnd",
	"user-prompt-submit":    "UserPromptSubmit",
	"pre-tool-use":          "PreToolUse",
	"post-tool-use":         "PostToolUse",
	"post-tool-use-failure": "PostToolUseFailure",
	"permission-denied":     "PermissionDenied",
	"permission-request":    "PermissionRequest",
	"notification":          "Notification",
	"subagent-start":        "SubagentStart",
	"stop":                  "Stop",
	"stop-failure":          "StopFailure",
	"interrupt":             "Interrupt",
	"subagent-stop":         "SubagentStop",
}

// hookPayload is the part of a Claude Code hook's stdin the lifecycle report reads.
type hookPayload struct {
	// AgentID is set on a hook that fired inside a subagent (Claude Code's common input field agent_id).
	AgentID          string `json:"agent_id"`
	AgentType        string `json:"agent_type"`
	Source           string `json:"source"`
	NotificationType string `json:"notification_type"`
	Message          string `json:"message"`
	ToolName         string `json:"tool_name"`
	ToolUseID        string `json:"tool_use_id"`
	// SessionID is the Claude session the hook fired in: what tells the terminal's own agent from a `claude -p` it runs
	// as a tool, which inherits the terminal's identity and this plugin.
	SessionID string `json:"session_id"`
	// Cwd is where the agent works when the hook fires (Claude Code's common input field cwd): the daemon's first
	// source for the terminal's place while the agent is in front.
	Cwd string `json:"cwd"`
	// ToolInput is the tool call's arguments. TodoWrite's is read for counts only (todoSteps): no item's text leaves this
	// process. A Bash command Claude is about to ask about goes to this host's session server, to be judged and not kept
	// (answerPermission); no report carries it.
	ToolInput json.RawMessage `json:"tool_input"`
	// PermissionMode is Claude Code's own: default, acceptEdits, plan and so on.
	PermissionMode string `json:"permission_mode"`
}

// maxTodoSteps bounds a task list the hook will count; a longer one is not reported.
const maxTodoSteps = 500

// todoSteps counts an agent's task list from its TodoWrite call: how many items are completed of how many. ok is false
// for any other tool, an unreadable list, or an empty or oversized one. Counts only — the daemon names the progress
// ("3 of 7 steps"), never the items.
func todoSteps(h hookPayload) (done, total int, ok bool) {
	if h.ToolName != "TodoWrite" || len(h.ToolInput) == 0 {
		return 0, 0, false
	}
	var in struct {
		Todos []struct {
			Status string `json:"status"`
		} `json:"todos"`
	}
	if json.Unmarshal(h.ToolInput, &in) != nil || len(in.Todos) == 0 || len(in.Todos) > maxTodoSteps {
		return 0, 0, false
	}
	for _, t := range in.Todos {
		if t.Status == "completed" {
			done++
		}
	}
	return done, len(in.Todos), true
}

// lifecycleState is where an agent's turn is, by the hook that fired — the authority the daemon holds until the
// next hook (AgentLifecycle.cs). "" when the hook says nothing about it (SubagentStart / SubagentStop, SessionEnd —
// the daemon reads those from the event itself; a Notification that is neither an input request nor the idle
// reminder). evidence is the line the dock shows, or "".
//
//	SessionStart (startup, resume, clear, compact) -> idle: at its prompt until the next prompt is submitted
//	UserPromptSubmit, PreToolUse, PostToolUse,
//	PostToolUseFailure, PermissionDenied            -> working (with an agent_id: sent as agentState, the daemon decides)
//	PermissionRequest                               -> needs-input (a permission dialog is up; a subagent's too)
//	Notification permission_prompt / elicitation    -> needs-input (with Claude's message)
//	Notification idle_prompt                        -> idle
//	Stop                                            -> idle
//	Interrupt (Esc, Ctrl+C: there is no Stop)       -> idle
//	StopFailure (the turn ended on an API error)    -> idle
func lifecycleState(event string, h hookPayload) (state, evidence string) {
	switch event {
	case "session-start":
		if h.Source == "resume" {
			return "idle", "resumed"
		}
		return "idle", ""
	case "user-prompt-submit", "pre-tool-use", "post-tool-use", "post-tool-use-failure", "permission-denied":
		return "working", ""
	case "permission-request":
		if t := strings.TrimSpace(h.ToolName); t != "" {
			return "needs-input", clipCell("Permission: "+t, 160)
		}
		return "needs-input", "Permission requested"
	case "stop":
		return "idle", ""
	case "interrupt":
		return "idle", "interrupted"
	case "stop-failure":
		return "idle", "the turn stopped on an error"
	case "notification":
		switch h.NotificationType {
		case "permission_prompt", "elicitation_dialog":
			return "needs-input", clipCell(h.Message, 160)
		case "idle_prompt":
			return "idle", ""
		case "":
			// An older Claude Code names no type: its permission and input requests say so in the message.
			m := strings.ToLower(h.Message)
			if strings.Contains(m, "permission") || strings.Contains(m, "needs your") || strings.Contains(m, "waiting for your input") {
				return "needs-input", clipCell(h.Message, 160)
			}
		}
	}
	return "", ""
}

// agentScopedEvents are the hooks whose lifecycle state is the turn of whoever fired them (agentState above).
var agentScopedEvents = map[string]bool{
	"user-prompt-submit": true, "pre-tool-use": true, "post-tool-use": true, "post-tool-use-failure": true,
	"permission-denied": true,
	"interrupt":         true, "stop-failure": true,
}

// hookFacts are the ids a hook names, relayed as they are: what the daemon reads to know a tool call or a subagent
// is running (AgentWork.cs). The daemon decides what they mean; the CLI only bounds them.
func hookFacts(params map[string]any, hookName string, h hookPayload) {
	params["event"] = hookName
	for key, v := range map[string]string{"toolUseId": h.ToolUseID, "toolName": h.ToolName, "agentId": h.AgentID, "agentType": h.AgentType, "session": h.SessionID, "sessionSource": h.Source} {
		if v != "" && len(v) <= 128 && !strings.ContainsAny(v, "\x00\r\n\t") {
			params[key] = v
		}
	}
	if h.Cwd != "" && len(h.Cwd) <= 4096 && !strings.ContainsAny(h.Cwd, "\x00\r\n\t") && filepath.IsAbs(h.Cwd) {
		params["cwd"] = h.Cwd
	}
}

// The daemon must know an /acp chat's agent when it asks: what may run there is the chat's own permission level.
func init() { callerTokenMethods = append(callerTokenMethods, "commandPolicy.judge") }

// answerPermission asks the session server whether the Bash command Claude is about to ask about may run
// (docs/features/command-approval.md), and answers Claude when it may, or when it is refused with what to do instead.
// False leaves it to Claude's own dialog: command approval is off, the command is on the blocklist or could not be read,
// the session server is too old, or there was no answer at all. The server decides; the CLI only passes it on.
func answerPermission(c hookCaller, h hookPayload, out io.Writer) bool {
	var in struct {
		Command   string `json:"command"`
		NoSandbox bool   `json:"dangerouslyDisableSandbox"`
	}
	// To leave Claude's sandbox, or plan mode, is more than the command: that stays the user's to answer.
	if h.PermissionMode == "plan" || h.ToolName != "Bash" || json.Unmarshal(h.ToolInput, &in) != nil || in.Command == "" || in.NoSandbox {
		return false
	}
	raw, err := c.Call("commandPolicy.judge", map[string]any{"command": in.Command})
	if err != nil {
		return false
	}
	var judged struct {
		Verdict string `json:"verdict"`
		Message string `json:"message"`
	}
	if json.Unmarshal(raw, &judged) != nil {
		return false
	}
	decision := map[string]any{}
	switch {
	case judged.Verdict == "allow":
		decision["behavior"] = "allow"
	case judged.Verdict == "refuse" && judged.Message != "":
		decision["behavior"] = "deny"
		decision["message"] = judged.Message
	default:
		return false
	}
	answer, err := json.Marshal(map[string]any{"hookSpecificOutput": map[string]any{"hookEventName": "PermissionRequest", "decision": decision}})
	if err != nil {
		return false
	}
	_, err = fmt.Fprintln(out, string(answer))
	return err == nil
}

// activityHook runs `bctl activity hook <event>`; it returns the exit code, which is always 0.
// It reports the agent's lifecycle state (lifecycleState) and, for Stop / SubagentStop, the background work still
// running behind the turn. A Bash command Claude is about to ask about is answered first, on out, when command approval
// has an answer (answerPermission): then nobody is asked, and nothing is reported. Outside a BeagleTerm terminal (no BEAGLE_PROCESS_ID / token) it does nothing.
func activityHook(args []string, in io.Reader, out, errOut io.Writer, connect func() (hookCaller, error)) int {
	hookName := ""
	if len(args) == 1 {
		hookName = hookEvents[args[0]]
	}
	if hookName == "" {
		fmt.Fprintln(errOut, "bctl: usage: bctl activity hook <event> (reads the hook's JSON on stdin); events: session-start, session-end, user-prompt-submit, pre-tool-use, post-tool-use, post-tool-use-failure, permission-denied, permission-request, notification, subagent-start, subagent-stop, stop, stop-failure, interrupt")
		return 0
	}
	event := args[0]
	process := os.Getenv("BEAGLE_PROCESS_ID")
	if process == "" || os.Getenv(ProcessTokenEnv) == "" {
		return 0
	}
	// When the hook fired, by this machine's clock (the daemon's: a terminal's hooks run where its daemon does). Each
	// hook is its own process on its own connection, so they can land out of order; the daemon orders them by this,
	// never by arrival (AgentLifecycle, AgentWork).
	firedAt := time.Now().UnixMilli()
	raw, err := readHookInput(in, hookInputLimit)
	if err != nil {
		// The event itself is still reported: it is what the dock's state is made of. Only its details are lost.
		fmt.Fprintf(errOut, "bctl: activity hook %s: %v; reported without its details\n", event, err)
		raw = nil
	}
	params := map[string]any{"processId": process, "at": firedAt}
	if event == "stop" || event == "subagent-stop" {
		if bg, ok := backgroundReportParams(process, strings.NewReader(string(raw))); ok {
			background := bg["background"].(map[string]any)
			if event == "stop" {
				addClosingWords(background, raw)
			}
			params["background"] = background
		}
	}
	var h hookPayload
	_ = json.Unmarshal(raw, &h)
	hookFacts(params, hookName, h)
	// The agent's own task list, as progress: the main agent's only (a subagent's list is its own small job).
	if event == "pre-tool-use" && h.AgentID == "" {
		if done, total, ok := todoSteps(h); ok {
			params["steps"] = map[string]any{"done": done, "total": total}
		}
	}
	if state, evidence := lifecycleState(event, h); state != "" {
		stateKey, lifecycleKey := "state", "lifecycle"
		// A hook that fired with an agent_id may be a subagent's — whose tool calls are not the terminal's turn: one
		// running after the turn ended reported "working" and retired the Stop's account of the background work — or
		// the agent's own, in a session started as `claude --agent x`, which puts an agent_id on every hook. Only the
		// daemon knows which ids SubagentStart announced, so the state goes as agentState and the daemon decides.
		// Permission prompts are the terminal's either way: a subagent's question still stops it.
		if h.AgentID != "" && agentScopedEvents[event] {
			stateKey, lifecycleKey = "agentState", "agentLifecycle"
		}
		params[stateKey] = state
		params[lifecycleKey] = "hook:" + hookName
		if evidence != "" {
			params["evidence"] = evidence
		}
	}
	// A Notification that is neither an input request nor the idle reminder says nothing the daemon reads: no call.
	if _, has := params["state"]; !has && event == "notification" {
		if _, bg := params["background"]; !bg {
			return 0
		}
	}
	// Whose hook this is: the daemon ignores a Claude hook for a terminal whose own agent is another one (a
	// `claude -p` that agy runs as a tool inherits the terminal's identity and this plugin) — ClaudeHookScope.
	params["hook"] = "claude"
	c, err := connect()
	if err != nil {
		fmt.Fprintf(errOut, "bctl: activity hook: %v\n", err)
		return 0
	}
	defer c.Close()
	if event == "permission-request" && answerPermission(c, h, out) {
		return 0
	}
	if _, err := c.Call("process.reportActivity", params); err != nil {
		fmt.Fprintf(errOut, "bctl: activity hook: %v\n", err)
	}
	return 0
}
